using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Attendance.Bridge;

/// <summary>
/// The bridge's own certificate, for machines set to send with HTTPS (Cloud Server Setting › HTTPS on).
/// Attendance machines do not check who made a certificate, so a self-made one is enough: it is created once in
/// App_Data\bridge-https.pfx (valid 10 years) and used again on every start.
/// </summary>
public static class BridgeCertificate
{
    public const string FileName = "bridge-https.pfx";

    public static X509Certificate2 LoadOrCreate(string dataDirectory, ILogger? log = null)
    {
        var file = Path.Combine(dataDirectory, FileName);
        if (File.Exists(file))
        {
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12FromFile(file, null, X509KeyStorageFlags.Exportable);
                if (existing.NotAfter > DateTime.Now.AddDays(30))
                    return existing;
            }
            catch (CryptographicException ex)
            {
                log?.LogWarning(ex, "The bridge's certificate could not be read; making a new one.");
            }
        }

        var certificate = Create();
        File.WriteAllBytes(file, certificate.Export(X509ContentType.Pkcs12));
        log?.LogInformation("Made the bridge's HTTPS certificate {File}", file);
        // Loaded from the file so Windows keeps the key for the secure connection.
        return X509CertificateLoader.LoadPkcs12FromFile(file, null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>RSA 2048 with SHA-256: what older machine firmware understands. Names this PC and its addresses.</summary>
    public static X509Certificate2 Create()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=Attendance Bridge ({Environment.MachineName})", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddDnsName(Environment.MachineName);
        names.AddIpAddress(IPAddress.Loopback);
        foreach (var address in LocalAddresses())
            names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // server
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));
    }

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }
}

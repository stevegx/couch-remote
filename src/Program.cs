using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Windows.Forms;

namespace CouchRemote;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var testHost = args.SequenceEqual(new[] { "--test-host" });
        if (testHost)
        {
            RemoteHost.RunTest();
            return;
        }

        using var singleInstance = new Mutex(true, @"Local\CouchRemote", out var ownsMutex);
        if (!ownsMutex)
        {
            MessageBox.Show("Το χειριστήριο τρέχει ήδη. Άνοιξέ το από το εικονίδιο δίπλα στο ρολόι.", "Couch Remote");
            return;
        }

        ApplicationConfiguration.Initialize();
        try
        {
            var networks = Network.Find();
            var storage = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CouchRemote");
            Directory.CreateDirectory(storage);
            using var certificate = Certificates.CreateServer(storage, networks.Select(network => network.Address));
            using var dimmer = new ScreenDimmer();
            using var host = new RemoteHost(networks, storage, certificate, dimmer);
            Application.Run(new SetupWindow(host, networks, storage, dimmer));
        }
        catch (Exception exception)
        {
            MessageBox.Show(exception.Message, "Couch Remote", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    internal static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
}

internal sealed record Network(string Name, IPAddress Address, int Prefix, bool HasGateway)
{
    public bool Contains(IPAddress remote)
    {
        var local = Address.GetAddressBytes();
        var other = remote.GetAddressBytes();
        if (other.Length != local.Length)
            return false;
        for (var index = 0; index < Prefix; index++)
        {
            var mask = 1 << (7 - index % 8);
            if ((local[index / 8] & mask) != (other[index / 8] & mask))
                return false;
        }
        return IsPrivate(remote);
    }

    public override string ToString() => $"{Name}  ·  {Address}";

    public static Network[] Find() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
        .SelectMany(adapter =>
        {
            var properties = adapter.GetIPProperties();
            return properties.UnicastAddresses.Where(address => IsPrivate(address.Address) && address.PrefixLength > 0)
                .Select(address => new Network(adapter.Name, address.Address, address.PrefixLength,
                    properties.GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == address.Address.AddressFamily)));
        })
        .OrderByDescending(network => network.HasGateway)
        .DistinctBy(network => network.Address)
        .ToArray();

    private static bool IsPrivate(IPAddress address) => address.GetAddressBytes() is
        [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _];
}

internal static class Certificates
{
    internal const string PublicFile = "CouchRemote-CA.cer";

    public static X509Certificate2 CreateServer(string directory, IEnumerable<IPAddress> addresses)
    {
        var keyFile = Path.Combine(directory, "ca.dpapi");
        using var root = LoadOrCreateRoot(keyFile);
        File.WriteAllBytes(Path.Combine(directory, PublicFile), root.Export(X509ContentType.Cert));

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Couch Remote", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        foreach (var address in addresses.Append(IPAddress.Loopback).Append(IPAddress.IPv6Loopback))
            names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var signed = request.Create(root, now.AddMinutes(-5), now.AddDays(30), RandomNumberGenerator.GetBytes(16));
        using var server = signed.CopyWithPrivateKey(key);
        // Schannel needs a Windows key container for an imported server certificate.
        var pkcs12 = server.Export(X509ContentType.Pfx);
        try { return X509CertificateLoader.LoadPkcs12(pkcs12, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(pkcs12); }
    }

    private static X509Certificate2 LoadOrCreateRoot(string path)
    {
        if (File.Exists(path))
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            try
            {
                var existing = X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.EphemeralKeySet);
                if (existing.NotAfter.ToUniversalTime() > DateTime.UtcNow.AddDays(31))
                    return existing;
                existing.Dispose();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        using var key = RSA.Create(3072);
        var identity = Convert.ToHexString(RandomNumberGenerator.GetBytes(4));
        var request = new CertificateRequest($"CN=Couch Remote {identity}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        var pfx = generated.Export(X509ContentType.Pfx);
        try
        {
            File.WriteAllBytes(path + ".tmp", ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            File.Move(path + ".tmp", path, true);
            return X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.EphemeralKeySet);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
}

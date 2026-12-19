using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Gitberth.Databases;

/// <summary>
/// The local certificate authority behind the Neon stand-ins (<see cref="NeonStandIn"/>): made once, the first time a
/// stand-in needs it, and kept in Gitberth's data folder (/data/neon: ca.crt, and its key in ca.key, which only Gitberth
/// reads and which never goes anywhere else; a backup carries it with the rest of Gitberth's data). Each stand-in gets a
/// certificate of its own from it for its names, with a key of its own; an app trusts the authority's certificate
/// (<see cref="AuthorityPem"/>), given to it as a file and NODE_EXTRA_CA_CERTS. It can vouch for nothing else: its name
/// constraints (critical) allow only names under neon.gitberth.internal and no address at all, so even its key, taken,
/// can't make a certificate an app would take for another site. ECDSA P-256 with SHA-256 both, which Node's TLS takes.
/// </summary>
public sealed class NeonCertificates(GitberthOptions options, TimeProvider? time = null)
{
    /// <summary>
    /// How long the authority is good for: ten years, as long as a private root usually lives. Apps carry its certificate, so
    /// it outlives everything it signs; the stand-ins' own certificates (two years) are made again long before they end.
    /// </summary>
    public static readonly TimeSpan AuthorityLifetime = TimeSpan.FromDays(3650);

    /// <summary>How long a stand-in's certificate is good for; Gitberth makes the stand-in again before it ends (<see cref="NeonStandIn.RenewBefore"/>).</summary>
    public static readonly TimeSpan ServerLifetime = TimeSpan.FromDays(730);

    /// <summary>The authority's name, as a certificate's issuer shows it.</summary>
    public const string AuthorityName = "Gitberth local CA for Neon stand-ins";

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private X509Certificate2? _authority;

    /// <summary>The folder the authority is kept in.</summary>
    public string Folder => Path.Combine(options.DataDir, "neon");

    /// <summary>Its certificate (PEM).</summary>
    public string CertificateFile => Path.Combine(Folder, "ca.crt");

    /// <summary>Its private key (PKCS #8 PEM), readable by Gitberth alone.</summary>
    public string KeyFile => Path.Combine(Folder, "ca.key");

    /// <summary>The authority with its key: the one kept in the data folder, or a new one made and kept there now.</summary>
    public X509Certificate2 Authority()
    {
        lock (_gate)
        {
            if (_authority is not null) return _authority;
            if (File.Exists(CertificateFile) && File.Exists(KeyFile))
            {
                _authority = X509Certificate2.CreateFromPem(File.ReadAllText(CertificateFile), File.ReadAllText(KeyFile));
                return _authority;
            }
            _authority = Make();
            return _authority;
        }
    }

    /// <summary>The authority's certificate as PEM: what an app trusts. Never its key.</summary>
    public string AuthorityPem() => Authority().ExportCertificatePem();

    /// <summary>
    /// A server certificate for <paramref name="names"/> (the first is its subject too), signed by the authority, with a new
    /// key of its own: both as PEM, and when it ends (<see cref="ServerLifetime"/>, never after the authority does).
    /// </summary>
    public (string CertificatePem, string KeyPem, DateTimeOffset NotAfter) Issue(IReadOnlyList<string> names)
    {
        ArgumentOutOfRangeException.ThrowIfZero(names.Count);
        var authority = Authority();
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + names[0]), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names) san.AddDnsName(name);
        request.CertificateExtensions.Add(san.Build(false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        var now = _time.GetUtcNow();
        var notAfter = now + ServerLifetime;
        var authorityEnds = new DateTimeOffset(authority.NotAfter.ToUniversalTime()).AddDays(-1);
        if (notAfter > authorityEnds) notAfter = authorityEnds;
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var certificate = request.Create(authority, now.AddMinutes(-5), notAfter, serial);
        return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem(), new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
    }

    // A new authority, written to the data folder: its key first, only Gitberth's to read, each file whole or not at all.
    private X509Certificate2 Make()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(new X500DistinguishedName($"CN={AuthorityName}, O=Gitberth"), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(NameConstraints(NeonStandIn.Domain));
        var now = _time.GetUtcNow();
        using var made = request.CreateSelfSigned(now.AddMinutes(-5), now + AuthorityLifetime);
        var certificatePem = made.ExportCertificatePem();
        var keyPem = key.ExportPkcs8PrivateKeyPem();
        Directory.CreateDirectory(Folder);
        Write(KeyFile, keyPem, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Write(CertificateFile, certificatePem, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        return X509Certificate2.CreateFromPem(certificatePem, keyPem);
    }

    /// <summary>
    /// NameConstraints (RFC 5280 4.2.1.10), critical: permitted, the DNS names under <paramref name="domain"/>; excluded, every
    /// IPv4 and IPv6 address (0.0.0.0/0, ::/0). A client that doesn't know the extension refuses the CA rather than ignore it.
    /// </summary>
    internal static X509Extension NameConstraints(string domain)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
            using (w.PushSequence())
                w.WriteCharacterString(UniversalTagNumber.IA5String, domain, new Asn1Tag(TagClass.ContextSpecific, 2));
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true)))
            {
                // iPAddress: an address and its mask, all zeroes: every IPv4 address, then every IPv6 one.
                using (w.PushSequence()) w.WriteOctetString(new byte[8], new Asn1Tag(TagClass.ContextSpecific, 7));
                using (w.PushSequence()) w.WriteOctetString(new byte[32], new Asn1Tag(TagClass.ContextSpecific, 7));
            }
        }
        return new X509Extension("2.5.29.30", w.Encode(), critical: true);
    }

    private static void Write(string path, string text, UnixFileMode mode)
    {
        var next = path + ".next";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(next, text);
        }
        else
        {
            using var file = new FileStream(next, new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = mode });
            using var writer = new StreamWriter(file);
            writer.Write(text);
        }
        File.Move(next, path, overwrite: true);
    }
}

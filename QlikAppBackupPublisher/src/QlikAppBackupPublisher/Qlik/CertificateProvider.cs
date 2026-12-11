using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using QlikAppBackupPublisher.Configuration;
using Serilog;

namespace QlikAppBackupPublisher.Qlik;

/// <summary>
/// client.pfx'i yükler ve sunucu sertifikasını doğrular.
/// root.cer isteğe bağlıdır. Güven kaynakları sırasıyla:
///   1) Windows sertifika deposu (Qlik CA makinede "Trusted Root" altında kuruluysa),
///   2) RootCertificatePath (verildiyse),
///   3) client.pfx içinde gelen CA sertifikaları,
///   4) AcceptAnyServerCertificate=true ise sunucu sertifikası doğrulanmadan kabul edilir (güvensiz).
/// </summary>
public sealed class CertificateProvider : IDisposable
{
    private readonly X509Certificate2Collection _trustAnchors = new();
    private readonly X509Certificate2Collection _pfxContents;
    private readonly bool _allowNameMismatch;
    private readonly bool _acceptAny;
    private readonly ILogger _log = Log.ForContext<CertificateProvider>();

    public X509Certificate2 ClientCertificate { get; }

    public CertificateProvider(QlikSettings settings)
    {
        if (!File.Exists(settings.ClientCertificatePath))
            throw new FileNotFoundException("İstemci sertifikası (client.pfx) bulunamadı.", settings.ClientCertificatePath);

        // pfx içinde istemci sertifikası + (varsa) CA zinciri olabilir.
        // Windows'ta SslStream ile EphemeralKeySet çalışmaz; UserKeySet kullanıyoruz.
        _pfxContents = new X509Certificate2Collection();
        _pfxContents.Import(settings.ClientCertificatePath, settings.ClientCertificatePassword, X509KeyStorageFlags.UserKeySet);

        ClientCertificate = _pfxContents.FirstOrDefault(c => c.HasPrivateKey)
            ?? throw new InvalidOperationException("client.pfx private key içermiyor. QMC'de 'Include secret key' ile export edin.");

        foreach (var ca in _pfxContents.Where(c => !ReferenceEquals(c, ClientCertificate) && IsCertificateAuthority(c)))
            _trustAnchors.Add(ca);
        var pfxCaCount = _trustAnchors.Count;

        if (!string.IsNullOrWhiteSpace(settings.RootCertificatePath))
        {
            if (!File.Exists(settings.RootCertificatePath))
                throw new FileNotFoundException(
                    "RootCertificatePath verilmiş ama dosya bulunamadı. root.cer kullanmayacaksanız bu ayarı boş bırakın (\"\").",
                    settings.RootCertificatePath);
            _trustAnchors.Add(new X509Certificate2(settings.RootCertificatePath));
        }

        _allowNameMismatch = settings.AllowCertificateNameMismatch;
        _acceptAny = settings.AcceptAnyServerCertificate;

        _log.Information("İstemci sertifikası yüklendi: {Subject} (bitiş {NotAfter:yyyy-MM-dd}); pfx içindeki CA sayısı: {PfxCa}, root.cer: {Root}",
            ClientCertificate.Subject, ClientCertificate.NotAfter, pfxCaCount,
            string.IsNullOrWhiteSpace(settings.RootCertificatePath) ? "kullanılmıyor" : settings.RootCertificatePath);

        if (_acceptAny)
            _log.Warning("AcceptAnyServerCertificate=true: sunucu sertifikası DOĞRULANMAYACAK. Yalnızca güvenilir iç ağda kullanın.");
    }

    public bool ValidateServerCertificate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true; // Windows deposu sertifikaya zaten güveniyor
        if (_acceptAny) return true;
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return false;

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) && !_allowNameMismatch)
        {
            _log.Error("Sunucu sertifikası adı eşleşmiyor: {Subject}. Host'u sertifikadaki ad ile verin veya AllowCertificateNameMismatch=true yapın.",
                certificate.Subject);
            return false;
        }

        if (!errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors)) return true;

        if (_trustAnchors.Count == 0)
        {
            _log.Error("Sunucu sertifikası ({Subject}) Windows deposunda güvenilir değil ve doğrulamak için CA sertifikası yok. " +
                       "Çözüm: Qlik CA'yı (root.cer) makinenin Trusted Root deposuna kurun, RootCertificatePath verin " +
                       "veya AcceptAnyServerCertificate=true yapın.", certificate.Subject);
            return false;
        }

        using var serverCert = new X509Certificate2(certificate);
        using var customChain = new X509Chain();
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.CustomTrustStore.AddRange(_trustAnchors);
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        if (chain is not null)
        {
            foreach (var element in chain.ChainElements)
                customChain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }

        var ok = customChain.Build(serverCert);
        if (!ok)
        {
            var status = string.Join(", ", customChain.ChainStatus.Select(s => s.Status));
            _log.Error("Sunucu sertifikası Qlik CA ile doğrulanamadı: {Subject} ({Status})", certificate.Subject, status);
        }
        return ok;
    }

    private static bool IsCertificateAuthority(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority) ||
        cert.SubjectName.RawData.AsSpan().SequenceEqual(cert.IssuerName.RawData); // self-signed kök

    public void Dispose()
    {
        foreach (var c in _pfxContents) c.Dispose();
        foreach (var c in _trustAnchors.Where(c => !_pfxContents.Contains(c))) c.Dispose();
    }
}

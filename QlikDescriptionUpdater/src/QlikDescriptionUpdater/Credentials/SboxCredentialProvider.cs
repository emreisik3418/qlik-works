using QlikDescriptionUpdater.Configuration;
#if SBOX_PROXY
using System.ServiceModel;
using QlikDescriptionUpdater.Sbox;
#endif

namespace QlikDescriptionUpdater.Credentials;

/// <summary>
/// Kimlik bilgisini Sbox (HsmService, WCF/SOAP) servisinden alır. universe-object-mapping/unv-csharp'taki
/// SboxCredentialProvider ile aynı çağrı: GetParametersWithName → değer "kullanici;sifre".
///
/// QlikDescriptionUpdater.Sbox namespace'indeki istemci sınıfları WSDL'den üretilir
/// (tools\generate-sbox-proxy.bat → Sbox\HsmServiceProxy.cs, gitignore'da). Dosya yoksa proje yine derlenir,
/// ancak Sbox kullanılmaya çalışıldığında açıklayıcı bir hata verilir.
/// </summary>
public sealed class SboxCredentialProvider(SboxSettings settings) : ICredentialProvider
{
    public static bool IsProxyAvailable =>
#if SBOX_PROXY
        true;
#else
        false;
#endif

#if SBOX_PROXY
    public async Task<Credential> GetAsync(CancellationToken ct)
    {
        var t = settings.DbTarget;
        var timeout = TimeSpan.FromSeconds(settings.TimeoutSeconds);
        var binding = new BasicHttpBinding(settings.Endpoint.StartsWith("https", StringComparison.OrdinalIgnoreCase)
            ? BasicHttpSecurityMode.Transport
            : BasicHttpSecurityMode.None)
        {
            OpenTimeout = timeout,
            SendTimeout = timeout,
            ReceiveTimeout = timeout,
            CloseTimeout = timeout,
            MaxReceivedMessageSize = 10 * 1024 * 1024
        };
        var client = new HsmServiceClient(binding, new EndpointAddress(settings.Endpoint));

        OpSysSensDataListDVO response;
        try
        {
            var request = new OpSysSensDataNameRequest
            {
                AppName = t.AppName,
                SubAppName = t.SubAppName,
                SensitiveDataName = t.SensitiveDataName,
                OperationRequest = new OpRequestDVO
                {
                    ClientIP = t.Ip,
                    ServerIP = t.Ip,
                    KullName = settings.Username,
                    KullPass = settings.Password
                }
            };
            response = await client.GetParametersWithNameAsync(request).WaitAsync(ct);
            await client.CloseAsync();
        }
        catch (Exception ex)
        {
            client.Abort(); // hatalı WCF kanalı Close ile değil Abort ile kapatılır
            if (ex is OperationCanceledException && ct.IsCancellationRequested) throw;
            throw new CredentialException($"Sbox çağrısı başarısız: {t}", ex);
        }

        if (response is null)
            throw new CredentialException($"Sbox boş yanıt döndü: {t}");
        if (!string.IsNullOrEmpty(response.OperationResult?.UserMsg))
            throw new CredentialException($"Sbox hata döndü ({t}): {response.OperationResult!.UserMsg}");

        var match = response.SensDataList?.FirstOrDefault(sd => sd is not null && sd.MBL_SENSDATA_NAME == t.SensitiveDataName);
        if (match is null)
            throw new CredentialException($"Sbox'ta kayıt bulunamadı: {t}");

        return Credential.ParseSboxValue(match.MBL_SENSDATA_ENCRYPTED_VALUE, t.ToString());
    }
#else
    public Task<Credential> GetAsync(CancellationToken ct) =>
        Task.FromException<Credential>(new CredentialException(
            "Sbox istemci sınıfları üretilmemiş (Sbox\\HsmServiceProxy.cs yok). " +
            "tools\\generate-sbox-proxy.bat \"<Sbox endpoint>?wsdl\" ile üretip projeyi yeniden derleyin. " +
            $"Hedef: {settings.DbTarget}"));
#endif
}

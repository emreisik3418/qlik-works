# Sbox proxy

Bu klasördeki `HsmServiceProxy.cs` dosyası **elle yazılmaz**, WSDL'den üretilir:

```
QlikAppBackupPublisher\tools\generate-sbox-proxy.bat "<Sbox endpoint>?wsdl"
```

- Araç: `dotnet tool install --global dotnet-svcutil` (bir kez).
- Dosya `.gitignore`'dadır (servis sözleşmesi ortama özel).
- Dosya yoksa proje yine derlenir ve testler çalışır; ancak `Source:CredentialSource=Sbox` iken Sbox çağrısı
  "istemci sınıfları üretilmemiş" hatası verir. Dosya varsa derlemede `SBOX_PROXY` sembolü otomatik tanımlanır.
- `universe-object-mapping\unv-csharp\UnvObjectMapping\Sbox\HsmServiceProxy.cs` .NET Framework (svcutil.exe) çıktısıdır;
  .NET 8'de derlenmeyeceği için buraya kopyalanmaz.

## Alternatif: Visual Studio "Add Service Reference"

Projeye sağ tık → **Add → Service Reference → WCF Web Service** ile de eklenebilir:

- **Namespace** alanına `QlikAppBackupPublisher.Sbox` yazın (kod bu namespace'i bekler).
- Üretilen `Connected Services\<ad>\Reference.cs` derlemede otomatik algılanır (build çıktısında
  "Sbox istemcisi: ..." satırı görünür). `Connected Services` klasörü `.gitignore`'dadır.
- İkisinden yalnızca birini kullanın; hem `Sbox\HsmServiceProxy.cs` hem `Reference.cs` aynı namespace'te olursa
  sınıflar iki kez tanımlanır.

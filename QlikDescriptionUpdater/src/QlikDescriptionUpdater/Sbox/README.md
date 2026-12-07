# Sbox proxy

Bu klasördeki `HsmServiceProxy.cs` dosyası **elle yazılmaz**, WSDL'den üretilir:

```
QlikDescriptionUpdater\tools\generate-sbox-proxy.bat "<Sbox endpoint>?wsdl"
```

- Araç: `dotnet tool install --global dotnet-svcutil` (bir kez).
- Dosya `.gitignore`'dadır (servis sözleşmesi ortama özel).
- Dosya yoksa proje yine derlenir ve testler çalışır; ancak `Source:CredentialSource=Sbox` iken Sbox çağrısı
  "istemci sınıfları üretilmemiş" hatası verir. Dosya varsa derlemede `SBOX_PROXY` sembolü otomatik tanımlanır.
- `universe-object-mapping\unv-csharp\UnvObjectMapping\Sbox\HsmServiceProxy.cs` .NET Framework (svcutil.exe) çıktısıdır;
  .NET 8'de derlenmeyeceği için buraya kopyalanmaz.

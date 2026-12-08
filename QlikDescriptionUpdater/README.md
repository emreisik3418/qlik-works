# QlikDescriptionUpdater

Qlik Sense Enterprise on Windows (QSEoW) app'lerinin (raporlarının) açıklamalarını, **güncel kaynak olan bir veritabanı sorgusuyla** periyodik olarak eşitleyen .NET 8 console uygulaması. Yapı, aynı repodaki `QlikSheetCleaner` ile aynıdır: sertifika + `X-Qlik-User` ile QRS, DRY-RUN varsayılanı, `EVET` onayı, Excel sonuç raporu, Serilog.

Varsayılan mod **DRY-RUN**'dır; hiçbir şey değişmez. Periyodik çalıştırma Windows Görev Zamanlayıcı ile yapılır (§6).

## 1. Nasıl çalışır

1. **Sorgu:** veritabanı kullanıcı/şifresi **Sbox**'tan alınır ve `Source` ayarındaki sorgu (Oracle veya SQL Server) çalıştırılır. Sorgu her app için `APP_ID` + `DESCRIPTION` döndürür; **doğru olan her zaman sorgudaki değerdir.**
2. **Doğrulama:** geçersiz GUID, boş açıklama, tekrar eden ve çelişen kayıtlar ayıklanır.
3. **Karşılaştırma (QRS GET `/qrs/app/{id}`):** Qlik'teki mevcut açıklama sorgudakiyle karşılaştırılır.
   - Aynıysa → `Unchanged`, hiçbir şey yazılmaz. Satır sonu farkları (`\r\n`/`\n`) ve baş/son boşluklar önemsenmez.
   - Farklıysa → `WouldUpdate`.
4. **EXECUTE:** önce değişecek app'lerin **eski açıklamaları JSON olarak yedeklenir**, ardından her app için
   `GET /qrs/app/{id}` → yalnızca `description` değiştirilir → `PUT /qrs/app/{id}` (geri kalan alanlar ve `modifiedDate` aynen gönderilir).
5. **Rapor:** `reports\description_update_{dryrun|execute}_{zaman}.xlsx`.

Uygulama **idempotent**'tir: her periyotta tüm sorgu sonucu karşılaştırılır, yalnızca farklı olan app'ler yazılır. Qlik'te biri açıklamayı elle değiştirirse bir sonraki çalıştırmada sorgudaki değere geri döner.

### Güvenlik önlemleri
| Durum | Davranış |
|---|---|
| Sbox'a ulaşılamadı / kayıt bulunamadı / değer `kullanici;sifre` formatında değil | Hiçbir app değiştirilmez, çıkış kodu `2` |
| Sorgu hata verdi (bağlantı, yetki, kolon adı) | Hiçbir app değiştirilmez, çıkış kodu `2` |
| Tek çalıştırmada `MaxUpdatesPerRun`'dan (varsayılan 200) fazla app değişecek | **Hiçbiri** yazılmaz, çıkış kodu `2`. Hatalı sorgu/veri ile toplu yanlış güncellemeyi önler |
| Karşılaştırma ile PUT arasında açıklamayı biri elle değiştirdi | O çalıştırmada üzerine yazılmaz (`Skipped`); bir sonraki periyotta yeniden değerlendirilir |
| QRS `409 Conflict` (app bu sırada başka nedenle değişti) | `Error`; bir sonraki periyotta tekrar denenir. PUT asla otomatik tekrar denenmez |
| Aynı `APP_ID` iki kez, aynı metinle | İkincisi `Skipped` |
| Aynı `APP_ID` iki kez, **farklı** metinle | İkisi de `Error`, hiçbiri yazılmaz |
| `DESCRIPTION` NULL/boş | Varsayılan `Skipped` (Qlik'teki açıklamaya dokunulmaz). `EmptyDescription=Clear` ise boşaltılır |
| App Qlik'te yok | `Error` (App bulunamadı) |
| Yedek dosyası yazılamadı | Hiçbir app değiştirilmeden durur |
| Önceki zamanlanmış çalışma hâlâ sürüyor | Yeni çalışma atlanır (exe klasöründeki `qlik-description-updater.lock` kilidi), çıkış kodu `3` |

## 2. Klasör yapısı

```
QlikDescriptionUpdater/
├── QlikDescriptionUpdater.sln
├── src/QlikDescriptionUpdater/
│   ├── Program.cs                      # System.CommandLine, Serilog, `ping` komutu
│   ├── appsettings.json
│   ├── queries/descriptions.sql        # kaynak sorgu (örnek)
│   ├── Configuration/AppSettings.cs    # config modeli + doğrulama
│   ├── Models/
│   │   ├── DescriptionRow.cs           # kayıt + sonuç, RowStatus
│   │   └── QrsModels.cs                # QRS DTO'ları
│   ├── Source/SqlDescriptionSource.cs  # Oracle / SQL Server sorgusu
│   ├── Credentials/                    # Credential, SboxCredentialProvider (HsmService, WCF)
│   ├── Sbox/HsmServiceProxy.cs         # WSDL'den üretilir, gitignore'da (bkz. §3.1)
│   ├── Qlik/                           # QlikSheetCleaner'dan alındı
│   │   ├── CertificateProvider.cs      # client.pfx / root.cer
│   │   ├── QlikIdentity.cs
│   │   ├── ReadRetryPolicy.cs          # Polly, yalnızca GET
│   │   └── QrsClient.cs                # GET app, PUT description
│   ├── Processing/
│   │   ├── DescriptionText.cs          # normalizasyon / karşılaştırma
│   │   ├── RowValidator.cs             # GUID, boş, tekrar, çelişki kontrolü
│   │   └── UpdateRunner.cs             # ana akış, emniyet sınırı, onay, yedek, paralellik
│   └── Reporting/ReportWriter.cs       # Results + UpdateSummary sayfaları
├── tools/generate-sbox-proxy.bat       # Sbox istemci sınıflarını üretir
└── tests/QlikDescriptionUpdater.Tests/ # xUnit
```

## 3. Yapılandırma (`appsettings.json`)

```jsonc
{
  "Qlik": {
    "Host": "qlik-central.sirket.local", "QrsPort": 4242,
    "ClientCertificatePath": "C:\\QlikCerts\\client.pfx",
    "ClientCertificatePassword": "",          // ortam değişkeni: QDU_Qlik__ClientCertificatePassword
    "RootCertificatePath": "", "AllowCertificateNameMismatch": false, "AcceptAnyServerCertificate": false,
    "UserDirectory": "INTERNAL", "UserId": "sa_api",
    "RequestTimeoutSeconds": 120, "ReadRetryCount": 3, "ReadRetryBaseDelaySeconds": 2
  },
  "Source": {
    "Provider": "Oracle",                     // Oracle | SqlServer
    "CredentialSource": "Sbox",               // Sbox | ConnectionString
    "ConnectionString": "Data Source=DB-SUNUCU:1521/SERVIS_ADI",  // Sbox modunda kullanıcı/şifre YOK
    "Query": "",                              // sorgu metni YA DA
    "QueryFile": "queries\\descriptions.sql", // .sql dosyası (ikisinden tam olarak biri)
    "AppIdColumn": "APP_ID", "DescriptionColumn": "DESCRIPTION",
    "CommandTimeoutSeconds": 120
  },
  "Sbox": {
    "Endpoint": "http://SBOX-SUNUCU/HsmService.svc",
    "Username": "",                           // Sbox'a giriş kullanıcısı (KullName) → appsettings.local.json
    "Password": "",                           // → appsettings.local.json
    "TimeoutSeconds": 30,
    "DbTarget": { "AppName": "", "SubAppName": "", "Ip": "", "SensitiveDataName": "" }
  },
  "Processing": {
    "MaxDegreeOfParallelism": 2,
    "EmptyDescription": "Skip",               // Skip | Clear
    "MaxDescriptionLength": 0,                // 0 = sınırsız
    "MaxUpdatesPerRun": 200,                  // emniyet sınırı, 0 = sınırsız
    "ReportFolder": "reports",
    "SkipReportWhenNothingChanged": true,     // periyodik çalıştırmada değişiklik/hata yoksa rapor yazma
    "BackupFolder": "D:\\QlikDescriptionUpdater\\backups"
  },
  "Logging": { "LogFolder": "logs", "MinimumLevel": "Information" }
}
```

- Göreli yollar (`QueryFile`, `ReportFolder`, `BackupFolder`, `LogFolder`) **exe klasörüne göre** çözülür; Görev Zamanlayıcı'nın çalışma dizini önemli değildir.
- **Şifreler ve sunucuya özel değerler `appsettings.local.json`'a** yazılır (örnek: `appsettings.local.example.json`).
  Bu dosya exe klasöründe durur, `appsettings.json`'daki aynı ayarları ezer, `.gitignore`'dadır ve `publish` üzerine yazmaz.
  Dosya izinlerini yalnızca görev hesabı ve yöneticiler okuyabilecek şekilde kısıtlayın
  (ör. `icacls appsettings.local.json /inheritance:r /grant:r "SIRKET\svc_qlik:R" "Administrators:F"`).
- İsterseniz her ayar `QDU_` önekli, `__` ayraçlı ortam değişkeniyle de ezilebilir (ör. `QDU_Processing__MaxUpdatesPerRun=1000`); ortam değişkenleri en son uygulanır.
- Sertifika export'u ve servis hesabı gereksinimleri `QlikSheetCleaner` README'sindeki §6.1–6.2 ile aynıdır. Bu araç **yalnızca QRS (4242)** kullanır, Engine'e (4747) bağlanmaz.

### 3.1 Sbox (veritabanı kullanıcı/şifresi)

`universe-object-mapping/unv-csharp`'taki ile aynı servis ve çağrı kullanılır: `HsmService.GetParametersWithName`,
dönen değer `kullanici;sifre`. Endpoint, Sbox kullanıcısı ve `DbTarget` alanları sunucudaki
`credentials.json`'dakilerle aynı biçimdedir (`appName, subAppName, ip, sensitiveDataName`).

- Kimlik bilgisi **her çalıştırmada** Sbox'tan yeniden alınır; Sbox'ta şifre değişirse uygulamaya dokunmak gerekmez.
- Alınan kullanıcı/şifre yalnızca bellekte bağlantı cümlesine eklenir; log, rapor ve yedeğe yazılmaz.
- Sbox modunda `Source:ConnectionString` kullanıcı/şifre içerirse uygulama başlamaz (iki kaynak karışmasın).
- Sbox'a giriş kullanıcısı/şifresi ve `DbTarget` değerleri `appsettings.local.json`'a yazılır; `appsettings.json`'a ve repoya **yazılmaz**.

**İstemci sınıflarını üretme (her makinede bir kez):**
```powershell
dotnet tool install --global dotnet-svcutil
QlikDescriptionUpdater\tools\generate-sbox-proxy.bat "http://SBOX-SUNUCU/HsmService.svc?wsdl"
# veya yerel dosyadan:  generate-sbox-proxy.bat C:\dev\libs\sbox\HsmService.wsdl
```
Çıktı `src/QlikDescriptionUpdater/Sbox/HsmServiceProxy.cs` (gitignore'da). Dosya yoksa proje yine derlenir ve testler
çalışır, ama Sbox çağrısı "istemci sınıfları üretilmemiş" hatası verir. `unv-csharp`'taki `svcutil.exe` çıktısı
.NET Framework içindir, burada kullanılmaz.

Sbox'a erişim yokken test için `"CredentialSource": "ConnectionString"` yapıp kullanıcı/şifreli bağlantı cümlesini
`appsettings.local.json` içinde `Source:ConnectionString` olarak verebilirsiniz.

### Bağlantı cümlesi örnekleri
```text
Oracle (Sbox):            Data Source=dbhost:1521/ORCLPDB1
Oracle (ConnectionString): User Id=QLIK_RO;Password=***;Data Source=dbhost:1521/ORCLPDB1
SqlServer:                Server=dbhost;Database=Catalog;TrustServerCertificate=true
```
Oracle'da Türkçe karakter seti (ör. `WE8ISO8859P9`) sürücü tarafından otomatik dönüştürülür. Sorgu için **salt okuma yetkili** bir kullanıcı önerilir.

## 4. Kaynak sorgu

`queries/descriptions.sql` örneği:

```sql
SELECT r.QLIK_APP_ID AS APP_ID,
       r.DESCRIPTION AS DESCRIPTION
FROM   QLIK_REPORT_CATALOG r
WHERE  r.IS_ACTIVE = 1
```

- Kolon adları alias ile `APP_ID` ve `DESCRIPTION` olmalı (ya da `Source:AppIdColumn`/`DescriptionColumn` ayarlanmalı; büyük/küçük harf önemsiz).
- `APP_ID`: Qlik app GUID'i (`VARCHAR2`/`NVARCHAR` metin ya da SQL Server `uniqueidentifier`). `{}` ve tiresiz biçim de kabul edilir.
- `DESCRIPTION`: `VARCHAR2`, `NVARCHAR` veya `CLOB`. Satır sonları korunur.
- Sorguda **olmayan** app'lere dokunulmaz.
- Oracle'da sondaki `;` otomatik temizlenir.

**Rapor** (`Results` sayfası): `SourceRow, AppId, AppName, Stream, AppPublished, AppOwner, Status (WouldUpdate/Updated/Unchanged/Skipped/Error), Reason, NewDescription, OldDescription, ProcessedAt` + `UpdateSummary` sayfası.

## 5. Derleme ve çalıştırma

```powershell
cd qlik-works\QlikDescriptionUpdater
tools\generate-sbox-proxy.bat "http://SBOX-SUNUCU/HsmService.svc?wsdl"   # bir kez
dotnet test
dotnet publish src/QlikDescriptionUpdater -c Release -r win-x64 --self-contained false -o C:\Tools\QlikDescriptionUpdater

cd C:\Tools\QlikDescriptionUpdater
copy appsettings.local.example.json appsettings.local.json   # bir kez; Sbox kullanıcı/şifre, DbTarget, pfx parolası
notepad appsettings.local.json

.\QlikDescriptionUpdater.exe ping                 # Sbox + veritabanı + QRS bağlantı testi
.\QlikDescriptionUpdater.exe                      # DRY-RUN: karşılaştır, rapor yaz
.\QlikDescriptionUpdater.exe --execute            # "EVET" onayı ister
.\QlikDescriptionUpdater.exe --execute --yes      # onaysız (zamanlanmış görev)
.\QlikDescriptionUpdater.exe -o D:\rapor.xlsx     # rapor yolunu açıkça ver
```

**Çıkış kodları:** `0` başarılı · `1` tamamlandı ama bazı kayıtlar Error · `2` kritik hata (Sbox, sorgu, config, sertifika, emniyet sınırı) · `3` iptal / onay yok / başka çalışma sürüyor.

**Önerilen ilk kullanım:** `ping` → DRY-RUN → raporu inceleyin → ilk toplu eşitleme `MaxUpdatesPerRun`'ı aşıyorsa sınırı o çalıştırma için ortam değişkeniyle artırın → `--execute` → sonra zamanlanmış görevi oluşturun.

## 6. Periyodik çalıştırma (Windows Görev Zamanlayıcı)

Örnek: her gün 06:30, `svc_qlik` hesabıyla:

```powershell
schtasks /Create /TN "Qlik\DescriptionUpdater" /SC DAILY /ST 06:30 /RU "SIRKET\svc_qlik" /RP * `
  /TR "\"C:\Tools\QlikDescriptionUpdater\QlikDescriptionUpdater.exe\" --execute --yes"
```

- Saatlik için `/SC HOURLY`, haftalık için `/SC WEEKLY /D MON`.
- Sbox şifresi ve pfx parolası exe klasöründeki `appsettings.local.json`'dan okunur; görev hesabının bu dosyayı okuma izni olmalı.
- Değişiklik ve hata olmayan çalıştırmalar rapor üretmez; yalnızca log yazılır (`logs\qlik-description-updater-execute-*.log`).
- Görev geçmişindeki "Last Run Result" çıkış kodunu gösterir (`0x1` kayıt hatası, `0x2` kritik hata/emniyet sınırı).

## 7. Geri alma

Her EXECUTE çalışması, değişmeden önceki değerleri `BackupFolder\descriptions_{zaman}.json` dosyasına yazar; rapordaki `OldDescription` kolonu da aynı bilgiyi taşır. Sorgu güncel kaynak olduğu için kalıcı düzeltme kaynakta yapılmalıdır; aksi halde bir sonraki periyotta sorgudaki değer tekrar yazılır.

## 8. Bilinen kısıtlar

- Güncellenen alan, QMC'de ve hub'daki app bilgi panelinde görünen **app açıklamasıdır** (QRS `app.description`). Yayınlanmış ve yayınlanmamış app'lerin ikisi de desteklenir.
- Hub, açık olan app sayfasında yeni açıklamayı sayfa yenilenene kadar göstermeyebilir.
- Sheet ve master item açıklamaları kapsam dışıdır; gerekirse Engine API (`SetProperties`) ile eklenebilir.
- PostgreSQL vb. başka bir veritabanı için `SqlDescriptionSource.OpenAsync`'e bir sağlayıcı eklemek yeterlidir.

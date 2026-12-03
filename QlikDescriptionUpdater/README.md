# QlikDescriptionUpdater

Qlik Sense Enterprise on Windows (QSEoW) app'lerinin (raporlarının) açıklamalarını, **güncel kaynak olan bir veritabanı sorgusuyla** periyodik olarak eşitleyen .NET 8 console uygulaması. Yapı, aynı repodaki `QlikSheetCleaner` ile aynıdır: sertifika + `X-Qlik-User` ile QRS, DRY-RUN varsayılanı, `EVET` onayı, Excel sonuç raporu, Serilog.

Varsayılan mod **DRY-RUN**'dır; hiçbir şey değişmez. Periyodik çalıştırma Windows Görev Zamanlayıcı ile yapılır (§6).

## 1. Nasıl çalışır

1. **Sorgu:** `Source` ayarındaki sorgu (Oracle veya SQL Server) çalıştırılır. Sorgu her app için `APP_ID` + `DESCRIPTION` döndürür; **doğru olan her zaman sorgudaki değerdir.**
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
| Sorgu hata verdi (bağlantı, yetki, kolon adı) | Hiçbir app değiştirilmez, çıkış kodu `2` |
| Tek çalıştırmada `MaxUpdatesPerRun`'dan (varsayılan 200) fazla app değişecek | **Hiçbiri** yazılmaz, çıkış kodu `2`. Hatalı sorgu/veri ile toplu yanlış güncellemeyi önler |
| Karşılaştırma ile PUT arasında açıklamayı biri elle değiştirdi | O çalıştırmada üzerine yazılmaz (`Skipped`); bir sonraki periyotta yeniden değerlendirilir |
| QRS `409 Conflict` (app bu sırada başka nedenle değişti) | `Error`; bir sonraki periyotta tekrar denenir. PUT asla otomatik tekrar denenmez |
| Aynı `APP_ID` iki kez, aynı metinle | İkincisi `Skipped` |
| Aynı `APP_ID` iki kez, **farklı** metinle | İkisi de `Error`, hiçbiri yazılmaz |
| `DESCRIPTION` NULL/boş | Varsayılan `Skipped` (Qlik'teki açıklamaya dokunulmaz). `EmptyDescription=Clear` ise boşaltılır |
| App Qlik'te yok | `Error` (App bulunamadı) |
| Yedek dosyası yazılamadı | Hiçbir app değiştirilmeden durur |
| Önceki zamanlanmış çalışma hâlâ sürüyor | Yeni çalışma atlanır (makine geneli kilit), çıkış kodu `3` |

## 2. Klasör yapısı

```
QlikDescriptionUpdater/
├── QlikDescriptionUpdater.sln
├── src/QlikDescriptionUpdater/
│   ├── Program.cs                      # System.CommandLine, Serilog, tek-instance kilidi, `ping` komutu
│   ├── appsettings.json
│   ├── queries/descriptions.sql        # kaynak sorgu (örnek)
│   ├── Configuration/AppSettings.cs    # config modeli + doğrulama
│   ├── Models/
│   │   ├── DescriptionRow.cs           # kayıt + sonuç, RowStatus
│   │   └── QrsModels.cs                # QRS DTO'ları
│   ├── Source/SqlDescriptionSource.cs  # Oracle / SQL Server sorgusu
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
    "ConnectionString": "",                   // ortam değişkeni: QDU_Source__ConnectionString
    "Query": "",                              // sorgu metni YA DA
    "QueryFile": "queries\\descriptions.sql", // .sql dosyası (ikisinden tam olarak biri)
    "AppIdColumn": "APP_ID", "DescriptionColumn": "DESCRIPTION",
    "CommandTimeoutSeconds": 120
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
- Her ayar `QDU_` önekli, `__` ayraçlı ortam değişkeniyle ezilebilir (ör. `QDU_Processing__MaxUpdatesPerRun=1000`).
- Sertifika export'u ve servis hesabı gereksinimleri `QlikSheetCleaner` README'sindeki §6.1–6.2 ile aynıdır. Bu araç **yalnızca QRS (4242)** kullanır, Engine'e (4747) bağlanmaz.

### Bağlantı cümlesi örnekleri
```text
Oracle:     User Id=QLIK_RO;Password=***;Data Source=dbhost:1521/ORCLPDB1
SqlServer:  Server=dbhost;Database=Catalog;Integrated Security=true;TrustServerCertificate=true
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
dotnet test
dotnet publish src/QlikDescriptionUpdater -c Release -r win-x64 --self-contained false -o C:\Tools\QlikDescriptionUpdater

cd C:\Tools\QlikDescriptionUpdater
$env:QDU_Source__ConnectionString = "User Id=QLIK_RO;Password=***;Data Source=dbhost:1521/ORCLPDB1"
$env:QDU_Qlik__ClientCertificatePassword = "***"

.\QlikDescriptionUpdater.exe ping                 # veritabanı + QRS bağlantı testi
.\QlikDescriptionUpdater.exe                      # DRY-RUN: karşılaştır, rapor yaz
.\QlikDescriptionUpdater.exe --execute            # "EVET" onayı ister
.\QlikDescriptionUpdater.exe --execute --yes      # onaysız (zamanlanmış görev)
.\QlikDescriptionUpdater.exe -o D:\rapor.xlsx     # rapor yolunu açıkça ver
```

**Çıkış kodları:** `0` başarılı · `1` tamamlandı ama bazı kayıtlar Error · `2` kritik hata (sorgu, config, sertifika, emniyet sınırı) · `3` iptal / onay yok / başka çalışma sürüyor.

**Önerilen ilk kullanım:** `ping` → DRY-RUN → raporu inceleyin → ilk toplu eşitleme `MaxUpdatesPerRun`'ı aşıyorsa sınırı o çalıştırma için ortam değişkeniyle artırın → `--execute` → sonra zamanlanmış görevi oluşturun.

## 6. Periyodik çalıştırma (Windows Görev Zamanlayıcı)

Örnek: her gün 06:30, `svc_qlik` hesabıyla:

```powershell
schtasks /Create /TN "Qlik\DescriptionUpdater" /SC DAILY /ST 06:30 /RU "SIRKET\svc_qlik" /RP * `
  /TR "\"C:\Tools\QlikDescriptionUpdater\QlikDescriptionUpdater.exe\" --execute --yes"
```

- Saatlik için `/SC HOURLY`, haftalık için `/SC WEEKLY /D MON`.
- Bağlantı cümlesini ve pfx parolasını görev hesabının kalıcı ortam değişkeni olarak verin (o hesapla oturum açıp `setx QDU_Source__ConnectionString "..."` ve `setx QDU_Qlik__ClientCertificatePassword "..."`).
- Değişiklik ve hata olmayan çalıştırmalar rapor üretmez; yalnızca log yazılır (`logs\qlik-description-updater-execute-*.log`).
- Görev geçmişindeki "Last Run Result" çıkış kodunu gösterir (`0x1` kayıt hatası, `0x2` kritik hata/emniyet sınırı).

## 7. Geri alma

Her EXECUTE çalışması, değişmeden önceki değerleri `BackupFolder\descriptions_{zaman}.json` dosyasına yazar; rapordaki `OldDescription` kolonu da aynı bilgiyi taşır. Sorgu güncel kaynak olduğu için kalıcı düzeltme kaynakta yapılmalıdır; aksi halde bir sonraki periyotta sorgudaki değer tekrar yazılır.

## 8. Bilinen kısıtlar

- Güncellenen alan, QMC'de ve hub'daki app bilgi panelinde görünen **app açıklamasıdır** (QRS `app.description`). Yayınlanmış ve yayınlanmamış app'lerin ikisi de desteklenir.
- Hub, açık olan app sayfasında yeni açıklamayı sayfa yenilenene kadar göstermeyebilir.
- Sheet ve master item açıklamaları kapsam dışıdır; gerekirse Engine API (`SetProperties`) ile eklenebilir.
- PostgreSQL vb. başka bir veritabanı için `SqlDescriptionSource.OpenAsync`'e bir sağlayıcı eklemek yeterlidir.

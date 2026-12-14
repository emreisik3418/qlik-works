# QlikAppBackupPublisher

Qlik Sense Enterprise on Windows (QSEoW) app'lerinin **datasız `.qvf` yedeğini** alıp hedef stream'e publish eden .NET 8 console uygulaması. Yapı aynı repodaki `QlikDescriptionUpdater` ile aynıdır: sertifika + `X-Qlik-User` ile QRS, Sbox'tan şifreli kimlik bilgisi, DRY-RUN varsayılanı, `EVET` onayı, Excel rapor, Serilog, kilit dosyası.

İki iş vardır:

| Komut | Kaynak | Hedef |
|---|---|---|
| `excel -i liste.xlsx` | Excel: **User + AppId** satırları | `ExcelJob:TargetStream` |
| `leavers` | SQL sorgusu: **işten ayrılan kullanıcılar** → QRS'te bu kullanıcılara ait app'ler | `LeaversJob:TargetStream` |

Varsayılan mod **DRY-RUN**'dır: plan ve rapor çıkar, hiçbir şey değişmez.

## 1. Nasıl çalışır

1. **Servis kullanıcısı (Sbox):** `Sbox:ServiceUserTarget` kaydından `DOMAIN\kullanici;sifre` okunur. Kullanıcı adı tüm QRS çağrılarında `X-Qlik-User` olarak gönderilir. Sertifika ile kimlik doğrulamada şifre gerekmediği için şifre kullanılmaz ve hiçbir yere yazılmaz.
2. **Node keşfi (tag):** central node'da `GET /qrs/servernodeconfiguration/full` ile node'lar ve tag'leri okunur.
   - **`Work`** tag'li node → export (yedek) ve app okuma
   - **`Stream`** tag'li node → import, sahip değişikliği, publish, replace
   Tag adları `Nodes:ExportNodeTag` / `Nodes:PublishNodeTag` ile değiştirilebilir. Aynı tag'de birden fazla node varsa varsayılan olarak hostName'e göre ilki seçilir (`WhenMultipleNodes=Error` ile durdurulabilir). Acil durumda `Nodes:*HostOverride` ile tag'e bakılmadan host verilebilir.
3. **Liste:**
   - `excel`: her satırın AppId'si Work node'undan okunur. App sahibi listedeki kullanıcı değilse `Error` olur (`RequireOwnerMatch=false` ile yalnızca uyarı).
   - `leavers`: DB kullanıcı/şifresi `Sbox:DbTarget`'tan alınır, sorgu çalışır; her kullanıcının app'leri `owner.userDirectory/userId` filtresiyle bulunur. Varsayılan olarak **yalnızca yayınlanmamış (Work) app'ler** alınır (`IncludePublishedApps`).
4. **Plan:** hedef stream'de aynı isimde app var mı, app daha önce işlendi mi (state dosyası), aynı çalıştırmada iki app aynı hedef ada mı düşüyor gibi kontroller yapılır.
5. **EXECUTE**, her app için:
   1. Work node'unda güncel bilgiler tekrar okunur.
   2. Work node'unda `POST /qrs/app/{id}/export/{token}?skipData=true` → `.qvf` aynı node'dan indirilir. Yanına bilgi dosyası (`.json`) yazılır.
   3. Stream node'unda (varsayılan `PublishMode=ImportedCopy`):
      `POST /qrs/app/upload?keepData=false` (yedekten yeni app) → sahibi orijinal sahip yapılır (`OwnerMode=Original`) → `PUT /qrs/app/{kopya}/publish?stream=..&name=..`
      Orijinal app'e **dokunulmaz**.
   4. Başarılı app `state\processed-{iş}.json` dosyasına yazılır; sonraki çalıştırmalarda tekrar işlenmez (`--force` hariç).
6. **Rapor:** `reports\{excel|leavers}_{dryrun|execute}_{zaman}.xlsx` (`Results` + `Summary`).

### Publish seçenekleri (her iş için ayrı)

| Ayar | Değerler |
|---|---|
| `PublishMode` | **`ImportedCopy`** (varsayılan): datasız yedek import edilir, oluşan kopya publish edilir. Yayınlanmış app'ler de yedeklenebilir. · `OriginalApp`: yedekten sonra orijinal app publish edilir (yalnızca yayınlanmamış app'ler; yayınlı app `Error`). |
| `OwnerMode` | **`Original`**: kopyanın sahibi orijinal app sahibi olur. · `ServiceUser`: import eden servis kullanıcısı sahip kalır. |
| `WhenTargetExists` | **`Skip`**: hedef stream'de aynı isimde app varsa atla. · `Replace`: mevcut app'in içeriği yedekle değiştirilir (`PUT /qrs/app/{kopya}/replace?app={hedef}`), hedefin id/sahip/stream'i korunur, geçici kopya silinir. · `CreateNew`: aynı isimle bir app daha publish edilir. |
| `NameTemplate` | `{AppName}` `{AppId}` `{OwnerUserId}` `{OwnerUserDirectory}` `{OwnerName}` `{Date}`. Varsayılan (iki iş için): `{AppName}_{OwnerUserId}_{AppId}`, ör. `Satış Raporu_9026098_84db4adc-...` |

> Not: yedek **datasızdır**; publish edilen kopya script, sheet ve master item'ları taşır ama veri içermez. Kullanıcılar veriyi görmek için reload gerekir.

### Güvenlik önlemleri

| Durum | Davranış |
|---|---|
| Sbox / sorgu / sertifika / node keşfi / hedef stream hatası | Hiçbir app işlenmez, çıkış kodu `2` |
| `Work` veya `Stream` tag'li node yok | Hiçbir app işlenmez; hata mesajında mevcut node'lar ve tag'leri listelenir |
| İşlenecek app sayısı `MaxAppsPerRun`'ı (varsayılan 100) aşıyor | **Hiçbiri** işlenmez, rapor yazılır, çıkış kodu `2` |
| Export hatası | Stream node'una hiçbir çağrı yapılmaz, app `Error` |
| Import sonrası owner/publish/replace hatası | Import edilen kopya silinir (`DeleteImportedCopyOnFailure`), app `Error`; yedek dosyası kalır |
| App daha önce aynı stream'e işlendi | `Skipped` (`--force` ile yeniden) |
| Aynı çalıştırmada iki app aynı hedef ada düşüyor | İkincisi `Error`; `NameTemplate`'e `{OwnerUserId}` / `{AppId}` ekleyin |
| `Replace` modunda hedef stream'de aynı adda birden fazla app | `Error` (hangisinin değişeceği belirsiz) |
| Import sonrası app Stream node'unda henüz görünmüyor / owner-publish "not found" (404 ya da 500 + "not found") | App görünene kadar beklenir (`ImportVisibleTimeoutSeconds`), owner ve publish `PublishRetryCount` kez tekrar denenir. Publish tekrarından önce app'in zaten hedef stream'de olup olmadığına bakılır; iki kez publish edilmez |
| Diğer POST/PUT/DELETE hataları | Otomatik tekrar denenmez (yalnızca GET ve `.qvf` indirme retry'lı). Hata mesajı adımı belirtir: `upload` / `owner` / `publish` / `replace adımında hata` |
| Önceki zamanlanmış çalışma sürüyor | Yeni çalışma atlanır (`qlik-app-backup-publisher.lock`), çıkış kodu `3` |

## 2. Klasör yapısı

```
QlikAppBackupPublisher/
├── QlikAppBackupPublisher.sln
├── samples/sample-list.xlsx              # Excel girdi örneği (User, AppId)
├── tools/generate-sbox-proxy.bat         # Sbox istemci sınıflarını üretir
├── src/QlikAppBackupPublisher/
│   ├── Program.cs                        # excel / leavers / ping komutları, Sbox kimliği, node istemcileri
│   ├── appsettings.json / appsettings.local.example.json
│   ├── queries/leavers.sql               # ayrılan kullanıcı sorgusu (örnek)
│   ├── Configuration/AppSettings.cs
│   ├── Credentials/                      # Credential, SboxCredentialProvider (DB + servis kullanıcısı)
│   ├── Sbox/                             # HsmServiceProxy.cs buraya üretilir (gitignore)
│   ├── Qlik/
│   │   ├── CertificateProvider.cs, ReadRetryPolicy.cs   # QlikDescriptionUpdater'dan
│   │   ├── QlikIdentity.cs               # DOMAIN\kullanici ayrıştırma
│   │   ├── NodeResolver.cs               # Work / Stream tag'li node seçimi
│   │   ├── IQlikNodes.cs                 # IExportNode / IPublishNode
│   │   └── QrsClient.cs                  # export, upload, owner, publish, replace, delete
│   ├── Input/
│   │   ├── ExcelListReader.cs            # User + AppId
│   │   ├── LeaverSource.cs               # Oracle / SQL Server sorgusu
│   │   └── WorkItemSources.cs            # liste → app'ler
│   ├── Processing/
│   │   ├── JobRunner.cs                  # plan, emniyet sınırı, onay, yedek + publish
│   │   ├── ProcessedLedger.cs            # state\processed-{iş}.json
│   │   ├── NameTemplate.cs, SingleInstanceLock.cs
│   └── Reporting/ReportWriter.cs
└── tests/QlikAppBackupPublisher.Tests/   # xUnit (sahte Work/Stream node'larıyla akış testleri)
```

## 3. Yapılandırma

```jsonc
{
  "Qlik": {
    "Host": "qlik-central.sirket.local",       // central: node keşfi için
    "QrsPort": 4242,
    "ClientCertificatePath": "C:\\QlikCerts\\client.pfx",   // tüm node'larda aynı sertifika
    "IdentitySource": "Sbox",                   // Sbox | Config
    "UserDirectory": "SIRKET",                  // Sbox'taki kullanıcı adında DOMAIN\ yoksa bu kullanılır
    "UserId": "",                               // yalnızca IdentitySource=Config
    "ExportTimeoutSeconds": 1800, "UploadTimeoutSeconds": 1800
  },
  "Nodes": { "ExportNodeTag": "Work", "PublishNodeTag": "Stream", "ExportHostOverride": "", "PublishHostOverride": "", "WhenMultipleNodes": "First" },
  "Sbox": {
    "Endpoint": "http://SBOX-SUNUCU/HsmService.svc",
    "Username": "", "Password": "",            // → appsettings.local.json
    "DbTarget":          { "AppName": "", "SubAppName": "", "Ip": "", "SensitiveDataName": "" },   // "kullanici;sifre"
    "ServiceUserTarget": { "AppName": "", "SubAppName": "", "Ip": "", "SensitiveDataName": "" }    // "DOMAIN\\kullanici;sifre"
  },
  "Database": { "Provider": "Oracle", "CredentialSource": "Sbox", "ConnectionString": "Data Source=DB-SUNUCU:1521/SERVIS_ADI" },
  "ExcelJob":   { "UserColumn": "User", "AppIdColumn": "AppId", "UserDirectories": [ "SIRKET", "SIRKETNET" ], "RequireOwnerMatch": true,
                  "TargetStream": "Yedek Uygulamalar", "PublishMode": "ImportedCopy", "OwnerMode": "Original",
                  "WhenTargetExists": "Skip", "NameTemplate": "{AppName}_{OwnerUserId}_{AppId}" },
  "LeaversJob": { "QueryFile": "queries\\leavers.sql", "UserDirectoryColumn": "USER_DIRECTORY", "UserIdColumn": "USER_ID",
                  "UserDirectories": [ "SIRKET", "SIRKETNET" ], "IncludePublishedApps": false,
                  "TargetStream": "Ayrilan Kullanici Uygulamalari", "NameTemplate": "{AppName}_{OwnerUserId}_{AppId}" },
  "Processing": { "MaxDegreeOfParallelism": 1, "MaxAppsPerRun": 100, "BackupFolder": "D:\\QlikAppBackupPublisher\\backups",
                  "ReportFolder": "reports", "StateFolder": "state", "DeleteImportedCopyOnFailure": true }
}
```

- Şifreler ve sunucuya özel değerler **`appsettings.local.json`**'a yazılır (örnek: `appsettings.local.example.json`, gitignore'da, publish ezmez). Dosya iznini görev hesabı ve yöneticilerle sınırlayın.
- Her ayar `QABP_` önekli ortam değişkeniyle ezilebilir (ör. `QABP_Processing__MaxAppsPerRun=500`).
- Göreli yollar exe klasörüne göre çözülür.
- `TargetStream` stream adı ya da id'si olabilir. Ad karşılaştırması Türkçe karakter farklarına dayanıklıdır; yine de id önerilir.
- **`UserDirectories`** (her iş için): kullanıcı `DOMAIN\` olmadan yazıldığında geçerli dizinler.
  - Tek dizin: kullanıcı o dizinde aranır.
  - Birden fazla dizin: kullanıcı adı eşleşen ve dizini listede olan sahip kabul edilir. Excel'de app sahibi bu dizinlerden birindeyse eşleşir; leavers'ta kullanıcının listedeki tüm dizinlerdeki app'leri alınır.
  - Boş liste: tüm dizinler geçerlidir.
  - `DOMAIN\kullanici` yazılan satırlar her zaman birebir karşılaştırılır. Eski `DefaultUserDirectory` ayarı, liste boşsa hâlâ geçerlidir.
- Sbox istemci sınıfları ve sertifika export'u `QlikDescriptionUpdater` README §3.1 ile aynıdır:
  `tools\generate-sbox-proxy.bat "http://SBOX-SUNUCU/HsmService.svc?wsdl"`.

### Servis kullanıcısı yetkileri
Servis kullanıcısının (`X-Qlik-User`) QRS'te şunlara yetkisi olmalı: tüm app'leri okuma ve export, app import (upload), app sahibi değiştirme, hedef stream'lere publish, (Replace modunda) hedef app'i değiştirme ve geçici kopyaları silme. Pratikte RootAdmin veya bu işlemlere izin veren bir security rule.

### Yedek dosyaları
`{BackupFolder}\{sicil}\{AppAdı}_{AppId}_{yyyyMMdd_HHmmss}.qvf` + aynı adla `.json` (app id, ad, sahip, stream, export node'u, iş, zaman).
Her kullanıcının (app sahibinin kullanıcı adı) tek bir klasörü vardır; klasör varsa yeniden kullanılır, Excel ve leavers yedekleri aynı klasörde birikir.

## 4. Girdiler

**Excel** (`samples/sample-list.xlsx`): başlıklar ilk 10 satırda aranır, büyük/küçük harf önemsiz. `User` `SIRKET\a12345` veya `a12345` (`UserDirectories` ile) olabilir. AppId `D`, `N` veya `{...}` biçiminde olabilir. Tekrar eden AppId'ler `Skipped`.

**Sorgu** (`queries/leavers.sql`): `USER_ID` zorunlu, `USER_DIRECTORY` isteğe bağlı. Sorguda olmayan kullanıcıların app'lerine dokunulmaz. Sorgu periyodik çalışacaksa state dosyası sayesinde aynı app tekrar yayınlanmaz; yine de sorguyu son N günle sınırlamak önerilir.

## 5. Derleme ve çalıştırma

```powershell
cd qlik-works\QlikAppBackupPublisher
tools\generate-sbox-proxy.bat "http://SBOX-SUNUCU/HsmService.svc?wsdl"   # bir kez
dotnet test
dotnet publish src/QlikAppBackupPublisher -c Release -r win-x64 --self-contained false -o C:\Tools\QlikAppBackupPublisher

cd C:\Tools\QlikAppBackupPublisher
copy appsettings.local.example.json appsettings.local.json   # Sbox kullanıcı/şifre, DbTarget, ServiceUserTarget, pfx parolası

.\QlikAppBackupPublisher.exe ping                                     # Sbox, DB, sertifika, Work/Stream node'ları, hedef stream'ler
.\QlikAppBackupPublisher.exe excel -i D:\liste.xlsx                   # DRY-RUN
.\QlikAppBackupPublisher.exe excel -i D:\liste.xlsx --execute         # "EVET" onayı ister
.\QlikAppBackupPublisher.exe leavers                                  # DRY-RUN
.\QlikAppBackupPublisher.exe leavers --execute --yes                  # zamanlanmış görev
.\QlikAppBackupPublisher.exe leavers --execute --force                # daha önce işlenenleri de yeniden işle
```

**Çıkış kodları:** `0` başarılı · `1` tamamlandı ama bazı app'ler Error · `2` kritik hata / emniyet sınırı · `3` iptal / onay yok / başka çalışma sürüyor.

**Önerilen ilk kullanım:** `ping` → DRY-RUN → raporu inceleyin → küçük bir Excel listesiyle `--execute` → QMC'de hedef stream'i kontrol edin → `leavers` için zamanlanmış görev.

```powershell
schtasks /Create /TN "Qlik\LeaversBackupPublish" /SC DAILY /ST 05:41 /RU "SIRKET\svc_qlik" /RP * `
  /TR "\"C:\Tools\QlikAppBackupPublisher\QlikAppBackupPublisher.exe\" leavers --execute --yes"
```

## 6. Bilinen kısıtlar

- Export her zaman `skipData=true` ile yapılır (datasız yedek); veri dahil yedek bu aracın kapsamında değildir.
- `OriginalApp` modunda yayınlanmış bir app başka bir stream'e taşınamaz (QRS publish yalnızca yayınlanmamış app'lerde çalışır); bu durumda `ImportedCopy` kullanın.
- `Replace` modunda hedef app'in verisi de datasız yedekle değişir.
- Sbox'tan gelen servis kullanıcısı şifresi kullanılmaz (sertifika ile kimlik doğrulama). pfx parolası `appsettings.local.json`'dan okunur.

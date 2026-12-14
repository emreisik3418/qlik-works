namespace QlikAppBackupPublisher.Configuration;

/// <summary>appsettings.json kökü.</summary>
public sealed class AppSettings
{
    public QlikSettings Qlik { get; set; } = new();
    public NodeSettings Nodes { get; set; } = new();
    public SboxSettings Sbox { get; set; } = new();
    public DatabaseSettings Database { get; set; } = new();
    public ExcelJobSettings ExcelJob { get; set; } = new();
    public LeaversJobSettings LeaversJob { get; set; } = new();
    public ProcessingSettings Processing { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();

    /// <summary>Hangi işin çalıştırılacağına göre doğrulama yapar (ping için job=null).</summary>
    public void Validate(JobKind? job)
    {
        var errors = new List<string>();

        Qlik.Host = QlikSettings.NormalizeHost(Qlik.Host);
        if (string.IsNullOrWhiteSpace(Qlik.Host)) errors.Add("Qlik:Host boş olamaz (central node, node keşfi için).");
        else if (Qlik.Host.Contains('/') || Qlik.Host.Contains(':'))
            errors.Add($"Qlik:Host yalnızca sunucu adı olmalı (ör. qlik.sirket.local), okunan: '{Qlik.Host}'.");
        if (string.IsNullOrWhiteSpace(Qlik.ClientCertificatePath)) errors.Add("Qlik:ClientCertificatePath boş olamaz.");
        if (Qlik.IdentitySource == IdentitySource.Config &&
            (string.IsNullOrWhiteSpace(Qlik.UserDirectory) || string.IsNullOrWhiteSpace(Qlik.UserId)))
            errors.Add("Qlik:IdentitySource=Config iken Qlik:UserDirectory ve Qlik:UserId boş olamaz.");
        if (Qlik.ReadRetryCount < 0) errors.Add("Qlik:ReadRetryCount negatif olamaz.");
        if (Qlik.RequestTimeoutSeconds < 1 || Qlik.ExportTimeoutSeconds < 1 || Qlik.UploadTimeoutSeconds < 1)
            errors.Add("Qlik zaman aşımı ayarları en az 1 sn olmalı.");

        Nodes.ExportHostOverride = QlikSettings.NormalizeHost(Nodes.ExportHostOverride);
        Nodes.PublishHostOverride = QlikSettings.NormalizeHost(Nodes.PublishHostOverride);
        if (string.IsNullOrWhiteSpace(Nodes.ExportNodeTag) && string.IsNullOrWhiteSpace(Nodes.ExportHostOverride))
            errors.Add("Nodes:ExportNodeTag (ör. Work) veya Nodes:ExportHostOverride verilmeli.");
        if (string.IsNullOrWhiteSpace(Nodes.PublishNodeTag) && string.IsNullOrWhiteSpace(Nodes.PublishHostOverride))
            errors.Add("Nodes:PublishNodeTag (ör. Stream) veya Nodes:PublishHostOverride verilmeli.");

        var needsSbox = Qlik.IdentitySource == IdentitySource.Sbox ||
                        ((job is null or JobKind.Leavers) && Database.CredentialSource == DbCredentialSource.Sbox);
        if (needsSbox)
        {
            if (string.IsNullOrWhiteSpace(Sbox.Endpoint)) errors.Add("Sbox:Endpoint boş olamaz.");
            if (string.IsNullOrWhiteSpace(Sbox.Username)) errors.Add("Sbox:Username boş olamaz.");
            if (string.IsNullOrWhiteSpace(Sbox.Password)) errors.Add("Sbox:Password boş olamaz (appsettings.local.json içine yazın).");
            if (Sbox.TimeoutSeconds < 1) errors.Add("Sbox:TimeoutSeconds en az 1 olmalı.");
        }
        if (Qlik.IdentitySource == IdentitySource.Sbox && !Sbox.ServiceUserTarget.IsComplete)
            errors.Add("Qlik:IdentitySource=Sbox iken Sbox:ServiceUserTarget alanları (AppName, SubAppName, Ip, SensitiveDataName) boş olamaz.");

        if (job is null or JobKind.Leavers)
        {
            if (string.IsNullOrWhiteSpace(Database.ConnectionString))
                errors.Add("Database:ConnectionString boş olamaz (Sbox kullanılıyorsa kullanıcı/şifre içermeyen bağlantı cümlesi).");
            if (Database.CredentialSource == DbCredentialSource.Sbox && !Sbox.DbTarget.IsComplete)
                errors.Add("Database:CredentialSource=Sbox iken Sbox:DbTarget alanları (AppName, SubAppName, Ip, SensitiveDataName) boş olamaz.");
            if (Database.CommandTimeoutSeconds < 1) errors.Add("Database:CommandTimeoutSeconds en az 1 olmalı.");
        }

        if (job == JobKind.Leavers)
        {
            var hasQuery = !string.IsNullOrWhiteSpace(LeaversJob.Query);
            var hasQueryFile = !string.IsNullOrWhiteSpace(LeaversJob.QueryFile);
            if (hasQuery == hasQueryFile) errors.Add("LeaversJob:Query ve LeaversJob:QueryFile'dan tam olarak biri verilmeli.");
            if (string.IsNullOrWhiteSpace(LeaversJob.UserIdColumn)) errors.Add("LeaversJob:UserIdColumn boş olamaz.");
            LeaversJob.ValidateCommon("LeaversJob", errors);
        }

        if (job == JobKind.Excel)
        {
            if (string.IsNullOrWhiteSpace(ExcelJob.UserColumn) || string.IsNullOrWhiteSpace(ExcelJob.AppIdColumn))
                errors.Add("ExcelJob:UserColumn ve ExcelJob:AppIdColumn boş olamaz.");
            if (ExcelJob.HeaderSearchRows < 1) errors.Add("ExcelJob:HeaderSearchRows en az 1 olmalı.");
            ExcelJob.ValidateCommon("ExcelJob", errors);
        }

        if (string.IsNullOrWhiteSpace(Processing.BackupFolder)) errors.Add("Processing:BackupFolder boş olamaz.");
        if (string.IsNullOrWhiteSpace(Processing.ReportFolder)) errors.Add("Processing:ReportFolder boş olamaz.");
        if (string.IsNullOrWhiteSpace(Processing.StateFolder)) errors.Add("Processing:StateFolder boş olamaz.");
        if (Processing.MaxAppsPerRun < 0) errors.Add("Processing:MaxAppsPerRun negatif olamaz (0 = sınırsız).");
        if (Processing.MaxDegreeOfParallelism < 1) errors.Add("Processing:MaxDegreeOfParallelism en az 1 olmalı.");

        if (errors.Count > 0)
            throw new InvalidOperationException("Geçersiz yapılandırma:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
    }
}

public enum JobKind
{
    /// <summary>Excel listesi: kullanıcı + AppId.</summary>
    Excel,
    /// <summary>SQL sorgusu: işten ayrılan kullanıcılar → app'leri.</summary>
    Leavers
}

public sealed class QlikSettings
{
    /// <summary>Central node FQDN (node keşfi ve ping için). https:// ve port yazılmaz.</summary>
    public string Host { get; set; } = "";

    /// <summary>"https://qlik.sirket.local:4242/qrs/" gibi girişlerden yalnızca sunucu adını çıkarır.</summary>
    public static string NormalizeHost(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.Contains("://") && Uri.TryCreate(h, UriKind.Absolute, out var uri)) return uri.Host;
        h = h.TrimEnd('/');
        var colon = h.LastIndexOf(':');
        if (colon > 0 && int.TryParse(h[(colon + 1)..], out _)) h = h[..colon];
        return h;
    }

    public int QrsPort { get; set; } = 4242;

    /// <summary>QMC'den export edilen client.pfx (private key içerir). Tüm node'larda aynı sertifika kullanılır.</summary>
    public string ClientCertificatePath { get; set; } = "";
    /// <summary>pfx parolası. appsettings.local.json içine yazın (repoya girmez).</summary>
    public string? ClientCertificatePassword { get; set; }
    public string? RootCertificatePath { get; set; }
    public bool AcceptAnyServerCertificate { get; set; } = false;
    public bool AllowCertificateNameMismatch { get; set; } = false;

    /// <summary>
    /// X-Qlik-User olarak gönderilecek servis kullanıcısının kaynağı.
    /// Sbox: Sbox:ServiceUserTarget kaydından "DOMAIN\kullanici;sifre" okunur (yalnızca kullanıcı adı kullanılır;
    /// sertifika ile kimlik doğrulamada şifre gerekmez). Config: UserDirectory + UserId.
    /// </summary>
    public IdentitySource IdentitySource { get; set; } = IdentitySource.Sbox;

    /// <summary>Config modunda servis kullanıcısının dizini; Sbox modunda kullanıcı adı "DOMAIN\" içermiyorsa bu kullanılır.</summary>
    public string UserDirectory { get; set; } = "";
    public string UserId { get; set; } = "";

    public int RequestTimeoutSeconds { get; set; } = 120;
    /// <summary>Export başlatma ve .qvf indirme için.</summary>
    public int ExportTimeoutSeconds { get; set; } = 1800;
    /// <summary>.qvf upload (import) için.</summary>
    public int UploadTimeoutSeconds { get; set; } = 1800;

    /// <summary>Sadece GET çağrılarında. POST/PUT/DELETE tekrar denenmez.</summary>
    public int ReadRetryCount { get; set; } = 3;
    public int ReadRetryBaseDelaySeconds { get; set; } = 2;
}

public enum IdentitySource
{
    Sbox,
    Config
}

/// <summary>
/// Export ve publish farklı node'lardan yapılır. Node'lar QMC'deki node tag'lerine göre bulunur
/// (QRS /qrs/servernodeconfiguration/full → tags). Override verilirse tag'e bakılmaz.
/// </summary>
public sealed class NodeSettings
{
    /// <summary>Export (.qvf yedek) yapılacak node'un tag'i.</summary>
    public string ExportNodeTag { get; set; } = "Work";
    /// <summary>Upload + publish yapılacak node'un tag'i.</summary>
    public string PublishNodeTag { get; set; } = "Stream";

    /// <summary>Doluysa tag'e bakılmadan bu host kullanılır (test / acil durum).</summary>
    public string? ExportHostOverride { get; set; }
    public string? PublishHostOverride { get; set; }

    /// <summary>Aynı tag'e sahip birden fazla node varsa: First (hostName'e göre ilk) veya Error.</summary>
    public MultipleNodeMode WhenMultipleNodes { get; set; } = MultipleNodeMode.First;
}

public enum MultipleNodeMode
{
    First,
    Error
}

/// <summary>Sbox (HsmService) erişimi; universe-object-mapping ve QlikDescriptionUpdater ile aynı servis.</summary>
public sealed class SboxSettings
{
    public string Endpoint { get; set; } = "";
    /// <summary>Sbox'a giriş kullanıcısı (KullName).</summary>
    public string Username { get; set; } = "";
    /// <summary>Sbox'a giriş şifresi (KullPass). appsettings.local.json içine yazın.</summary>
    public string Password { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 30;
    /// <summary>Veritabanı kullanıcı/şifresi ("kullanici;sifre").</summary>
    public SboxTarget DbTarget { get; set; } = new();
    /// <summary>Qlik servis kullanıcısı ("DOMAIN\kullanici;sifre").</summary>
    public SboxTarget ServiceUserTarget { get; set; } = new();
}

public sealed class SboxTarget
{
    public string AppName { get; set; } = "";
    public string SubAppName { get; set; } = "";
    public string Ip { get; set; } = "";
    public string SensitiveDataName { get; set; } = "";

    public bool IsComplete =>
        !string.IsNullOrWhiteSpace(AppName) && !string.IsNullOrWhiteSpace(SubAppName) &&
        !string.IsNullOrWhiteSpace(Ip) && !string.IsNullOrWhiteSpace(SensitiveDataName);

    public override string ToString() => $"{AppName}/{SubAppName}/{SensitiveDataName}";
}

public sealed class DatabaseSettings
{
    public DbProvider Provider { get; set; } = DbProvider.Oracle;
    public DbCredentialSource CredentialSource { get; set; } = DbCredentialSource.Sbox;
    /// <summary>Sbox modunda kullanıcı/şifre içermez, ör. "Data Source=dbhost:1521/SERVIS".</summary>
    public string ConnectionString { get; set; } = "";
    public int CommandTimeoutSeconds { get; set; } = 120;
}

public enum DbProvider
{
    Oracle,
    SqlServer
}

public enum DbCredentialSource
{
    Sbox,
    ConnectionString
}

/// <summary>Publish edilecek şey.</summary>
public enum PublishMode
{
    /// <summary>Datasız .qvf yedeği Stream node'una import edilir, oluşan kopya hedef stream'e publish edilir. Orijinal app'e dokunulmaz.</summary>
    ImportedCopy,
    /// <summary>Yedek alındıktan sonra orijinal app hedef stream'e publish edilir (yalnızca yayınlanmamış app'ler).</summary>
    OriginalApp
}

/// <summary>Publish edilen app'in sahibi.</summary>
public enum OwnerMode
{
    /// <summary>Orijinal app'in sahibi (ImportedCopy'de kopyanın sahibi değiştirilir).</summary>
    Original,
    /// <summary>Servis kullanıcısı (import eden) sahip kalır.</summary>
    ServiceUser
}

/// <summary>Hedef stream'de aynı isimde app varsa.</summary>
public enum ExistingTargetMode
{
    /// <summary>Hiçbir şey yapılmaz (Skipped).</summary>
    Skip,
    /// <summary>Mevcut app'in içeriği yedekle değiştirilir (QRS replace). Mevcut app'in id'si, sahibi ve stream'i korunur.</summary>
    Replace,
    /// <summary>Aynı isimle yeni bir app daha publish edilir.</summary>
    CreateNew
}

/// <summary>İki işin ortak ayarları.</summary>
public abstract class PublishJobSettings
{
    /// <summary>Hedef stream adı veya id'si.</summary>
    public string TargetStream { get; set; } = "";
    public PublishMode PublishMode { get; set; } = PublishMode.ImportedCopy;
    public OwnerMode OwnerMode { get; set; } = OwnerMode.Original;
    public ExistingTargetMode WhenTargetExists { get; set; } = ExistingTargetMode.Skip;

    /// <summary>
    /// Publish adı. Yer tutucular: {AppName} {AppId} {OwnerUserId} {OwnerUserDirectory} {OwnerName} {Date} (yyyyMMdd).
    /// </summary>
    public string NameTemplate { get; set; } = "{AppName}_{OwnerUserId}_{AppId}";

    /// <summary>Daha önce aynı hedef stream'e işlenmiş app'leri (state dosyası) atla. --force ile ezilebilir.</summary>
    public bool SkipAlreadyProcessed { get; set; } = true;

    /// <summary>
    /// Kullanıcı "DOMAIN\" olmadan yazıldığında geçerli dizinler, ör. ["SIRKET", "SIRKETNET"].
    /// Tek dizin varsa kullanıcı o dizinde aranır; birden fazlaysa kullanıcı adı eşleşen ve dizini listede olan sahip kabul edilir.
    /// Liste (ve DefaultUserDirectory) boşsa tüm dizinler geçerlidir.
    /// </summary>
    public List<string> UserDirectories { get; set; } = [];

    /// <summary>Eski tek dizin ayarı; UserDirectories boşsa kullanılır.</summary>
    public string DefaultUserDirectory { get; set; } = "";

    public IReadOnlyList<string> EffectiveUserDirectories
    {
        get
        {
            var list = UserDirectories.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (list.Count == 0 && !string.IsNullOrWhiteSpace(DefaultUserDirectory)) list.Add(DefaultUserDirectory.Trim());
            return list;
        }
    }

    internal void ValidateCommon(string section, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(TargetStream)) errors.Add($"{section}:TargetStream boş olamaz.");
        if (string.IsNullOrWhiteSpace(NameTemplate)) errors.Add($"{section}:NameTemplate boş olamaz.");
        if (PublishMode == PublishMode.OriginalApp && OwnerMode == OwnerMode.ServiceUser)
            errors.Add($"{section}: PublishMode=OriginalApp iken OwnerMode=ServiceUser desteklenmez (orijinal app'in sahibi değiştirilmez).");
    }
}

/// <summary>Excel listesi: kullanıcı + AppId satırları.</summary>
public sealed class ExcelJobSettings : PublishJobSettings
{
    /// <summary>Boşsa ilk sayfa.</summary>
    public string SheetName { get; set; } = "";
    public int HeaderSearchRows { get; set; } = 10;
    public string UserColumn { get; set; } = "User";
    public string AppIdColumn { get; set; } = "AppId";
    /// <summary>true: app sahibi Excel'deki kullanıcı değilse Error. false: uyarı yazılır, devam edilir.</summary>
    public bool RequireOwnerMatch { get; set; } = true;
}

/// <summary>SQL sorgusu: işten ayrılan kullanıcılar; app'leri QRS'ten owner'a göre bulunur.</summary>
public sealed class LeaversJobSettings : PublishJobSettings
{
    public string? Query { get; set; }
    public string? QueryFile { get; set; } = "queries\\leavers.sql";
    /// <summary>Kolon yoksa veya boşsa UserDirectories kullanılır. Değer "DOMAIN\kullanici" ise dizin oradan alınır.</summary>
    public string UserDirectoryColumn { get; set; } = "USER_DIRECTORY";
    public string UserIdColumn { get; set; } = "USER_ID";
    /// <summary>false: yalnızca yayınlanmamış (Work) app'ler. true: kullanıcının yayınlanmış app'leri de.</summary>
    public bool IncludePublishedApps { get; set; } = false;
}

public sealed class ProcessingSettings
{
    public int MaxDegreeOfParallelism { get; set; } = 1;
    /// <summary>Emniyet sınırı: tek çalıştırmada bundan fazla app işlenecekse hiçbiri işlenmez (0 = sınırsız).</summary>
    public int MaxAppsPerRun { get; set; } = 100;
    public string BackupFolder { get; set; } = "backups";
    public string ReportFolder { get; set; } = "reports";
    /// <summary>İşlenen app kayıtları (tekrar işlemeyi önler).</summary>
    public string StateFolder { get; set; } = "state";
    /// <summary>
    /// Import sonrası yeni app'in Stream node'unda görünmesi için en fazla beklenecek süre.
    /// Upload hemen ardından yapılan owner/publish çağrıları "not found" alabiliyor.
    /// </summary>
    public int ImportVisibleTimeoutSeconds { get; set; } = 60;
    /// <summary>Owner/publish "not found" (404 veya 500 + not found) alırsa kaç kez tekrar denensin.</summary>
    public int PublishRetryCount { get; set; } = 5;
    public int PublishRetryDelaySeconds { get; set; } = 3;

    /// <summary>Import edilen kopya publish/replace sırasında hata alırsa silinsin mi (yetim kopya kalmasın).</summary>
    public bool DeleteImportedCopyOnFailure { get; set; } = true;
    /// <summary>EXECUTE'ta hiçbir şey yapılmadıysa ve hata yoksa rapor yazma.</summary>
    public bool SkipReportWhenNothingChanged { get; set; } = true;
}

public sealed class LoggingSettings
{
    public string LogFolder { get; set; } = "logs";
    public string MinimumLevel { get; set; } = "Information";
}

public static class AppPaths
{
    /// <summary>Göreli yolları exe klasörüne göre çözer (Görev Zamanlayıcı'da çalışma dizini System32 olabilir).</summary>
    public static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
}

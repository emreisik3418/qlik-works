namespace QlikDescriptionUpdater.Configuration;

/// <summary>Root of appsettings.json.</summary>
public sealed class AppSettings
{
    public QlikSettings Qlik { get; set; } = new();
    public SourceSettings Source { get; set; } = new();
    public SboxSettings Sbox { get; set; } = new();
    public ProcessingSettings Processing { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();

    public void Validate()
    {
        var errors = new List<string>();
        Qlik.Host = QlikSettings.NormalizeHost(Qlik.Host);
        if (string.IsNullOrWhiteSpace(Qlik.Host)) errors.Add("Qlik:Host boş olamaz.");
        else if (Qlik.Host.Contains('/') || Qlik.Host.Contains(':'))
            errors.Add($"Qlik:Host yalnızca sunucu adı olmalı (ör. qlik.sirket.local), okunan: '{Qlik.Host}'.");
        if (string.IsNullOrWhiteSpace(Qlik.ClientCertificatePath)) errors.Add("Qlik:ClientCertificatePath boş olamaz.");
        if (string.IsNullOrWhiteSpace(Qlik.UserDirectory) || string.IsNullOrWhiteSpace(Qlik.UserId))
            errors.Add("Qlik:UserDirectory ve Qlik:UserId boş olamaz.");
        if (string.IsNullOrWhiteSpace(Source.ConnectionString))
            errors.Add("Source:ConnectionString boş olamaz (Sbox kullanılıyorsa kullanıcı/şifre içermeyen bağlantı cümlesi).");
        if (Source.CredentialSource == DbCredentialSource.Sbox)
        {
            if (string.IsNullOrWhiteSpace(Sbox.Endpoint)) errors.Add("Sbox:Endpoint boş olamaz.");
            if (string.IsNullOrWhiteSpace(Sbox.Username)) errors.Add("Sbox:Username boş olamaz.");
            if (string.IsNullOrWhiteSpace(Sbox.Password)) errors.Add("Sbox:Password boş olamaz (appsettings.local.json içine yazın).");
            if (Sbox.TimeoutSeconds < 1) errors.Add("Sbox:TimeoutSeconds en az 1 olmalı.");
            var t = Sbox.DbTarget;
            if (string.IsNullOrWhiteSpace(t.AppName) || string.IsNullOrWhiteSpace(t.SubAppName) ||
                string.IsNullOrWhiteSpace(t.Ip) || string.IsNullOrWhiteSpace(t.SensitiveDataName))
                errors.Add("Sbox:DbTarget alanları (AppName, SubAppName, Ip, SensitiveDataName) boş olamaz.");
        }
        var hasQuery = !string.IsNullOrWhiteSpace(Source.Query);
        var hasQueryFile = !string.IsNullOrWhiteSpace(Source.QueryFile);
        if (hasQuery == hasQueryFile) errors.Add("Source:Query ve Source:QueryFile'dan tam olarak biri verilmeli.");
        if (string.IsNullOrWhiteSpace(Source.AppIdColumn)) errors.Add("Source:AppIdColumn boş olamaz.");
        if (string.IsNullOrWhiteSpace(Source.DescriptionColumn)) errors.Add("Source:DescriptionColumn boş olamaz.");
        if (Source.CommandTimeoutSeconds < 1) errors.Add("Source:CommandTimeoutSeconds en az 1 olmalı.");
        if (string.IsNullOrWhiteSpace(Processing.BackupFolder)) errors.Add("Processing:BackupFolder boş olamaz.");
        if (string.IsNullOrWhiteSpace(Processing.ReportFolder)) errors.Add("Processing:ReportFolder boş olamaz.");
        if (Processing.MaxUpdatesPerRun < 0) errors.Add("Processing:MaxUpdatesPerRun negatif olamaz (0 = sınırsız).");
        if (Processing.MaxDegreeOfParallelism < 1) errors.Add("Processing:MaxDegreeOfParallelism en az 1 olmalı.");
        if (Processing.MaxDescriptionLength < 0) errors.Add("Processing:MaxDescriptionLength negatif olamaz (0 = sınırsız).");
        if (Qlik.ReadRetryCount < 0) errors.Add("Qlik:ReadRetryCount negatif olamaz.");

        if (errors.Count > 0)
            throw new InvalidOperationException("Geçersiz yapılandırma:" + Environment.NewLine + string.Join(Environment.NewLine, errors));
    }
}

public sealed class QlikSettings
{
    /// <summary>Central node FQDN, ör. qlik.sirket.local (sertifikadaki ad ile aynı olmalı). https:// ve port yazılmaz.</summary>
    public string Host { get; set; } = "";

    /// <summary>
    /// "https://qlik.sirket.local:4242/qrs/" gibi girişlerden yalnızca sunucu adını çıkarır (port QrsPort'tan gelir).
    /// </summary>
    public static string NormalizeHost(string? host)
    {
        var h = (host ?? "").Trim();
        if (h.Contains("://") && Uri.TryCreate(h, UriKind.Absolute, out var uri)) return uri.Host;
        h = h.TrimEnd('/');
        var colon = h.LastIndexOf(':');
        if (colon > 0 && int.TryParse(h[(colon + 1)..], out _)) h = h[..colon]; // "host:4242" → "host"
        return h;
    }
    public int QrsPort { get; set; } = 4242;

    /// <summary>QMC'den export edilen client.pfx (private key içerir).</summary>
    public string ClientCertificatePath { get; set; } = "";
    /// <summary>pfx parolası. appsettings.local.json içine yazın (repoya girmez).</summary>
    public string? ClientCertificatePassword { get; set; }
    /// <summary>İSTEĞE BAĞLI: root.cer. Boşsa Windows deposu + client.pfx içindeki CA kullanılır.</summary>
    public string? RootCertificatePath { get; set; }
    /// <summary>true ise sunucu sertifikası hiç doğrulanmaz (güvensiz). Varsayılan false.</summary>
    public bool AcceptAnyServerCertificate { get; set; } = false;
    /// <summary>Sunucu sertifikasındaki ad Host ile eşleşmezse yine de kabul et (zincir yine doğrulanır).</summary>
    public bool AllowCertificateNameMismatch { get; set; } = false;

    public string UserDirectory { get; set; } = "INTERNAL";
    public string UserId { get; set; } = "sa_api";

    public int RequestTimeoutSeconds { get; set; } = 120;

    /// <summary>Sadece GET çağrılarında kullanılan retry sayısı. PUT tekrar denenmez.</summary>
    public int ReadRetryCount { get; set; } = 3;
    public int ReadRetryBaseDelaySeconds { get; set; } = 2;
}

/// <summary>Açıklamaların güncel kaynağı: veritabanı sorgusu.</summary>
public sealed class SourceSettings
{
    public DbProvider Provider { get; set; } = DbProvider.Oracle;

    /// <summary>
    /// Veritabanı kullanıcı/şifresinin kaynağı. Sbox: bağlantı cümlesinde kullanıcı/şifre OLMAZ, her çalıştırmada
    /// Sbox'tan alınıp eklenir. ConnectionString: kullanıcı/şifre bağlantı cümlesinin içindedir.
    /// </summary>
    public DbCredentialSource CredentialSource { get; set; } = DbCredentialSource.Sbox;

    /// <summary>
    /// Sbox modunda yalnızca sunucu bilgisi, ör. Oracle: "Data Source=dbhost:1521/SERVIS_ADI".
    /// ConnectionString modunda kullanıcı/şifre dahil; o durumda ortam değişkeni önerilir: QDU_Source__ConnectionString.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Sorgu metni. QueryFile ile birlikte verilemez.</summary>
    public string? Query { get; set; }

    /// <summary>Sorguyu içeren .sql dosyası (göreli yol exe klasörüne göre çözülür). Query ile birlikte verilemez.</summary>
    public string? QueryFile { get; set; }

    /// <summary>Sorgu sonucundaki kolon adları (büyük/küçük harf önemsiz).</summary>
    public string AppIdColumn { get; set; } = "APP_ID";
    public string DescriptionColumn { get; set; } = "DESCRIPTION";

    public int CommandTimeoutSeconds { get; set; } = 120;
}

public enum DbCredentialSource
{
    Sbox,
    ConnectionString
}

/// <summary>Sbox (HsmService) erişimi. Aynı bilgiler universe-object-mapping'deki credentials.json'da da var.</summary>
public sealed class SboxSettings
{
    /// <summary>ör. http://SBOX-SUNUCU/HsmService.svc</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>Sbox'a giriş kullanıcısı (KullName).</summary>
    public string Username { get; set; } = "";
    /// <summary>Sbox'a giriş şifresi (KullPass). appsettings.local.json içine yazın (repoya girmez).</summary>
    public string Password { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 30;
    /// <summary>Veritabanı kullanıcı/şifresinin Sbox'taki kaydı.</summary>
    public SboxTarget DbTarget { get; set; } = new();
}

/// <summary>Sbox'ta tek bir kimlik bilgisi kaydının yeri.</summary>
public sealed class SboxTarget
{
    public string AppName { get; set; } = "";
    public string SubAppName { get; set; } = "";
    public string Ip { get; set; } = "";
    public string SensitiveDataName { get; set; } = "";

    public override string ToString() => $"{AppName}/{SubAppName}/{SensitiveDataName}";
}

public enum DbProvider
{
    Oracle,
    SqlServer
}

public sealed class ProcessingSettings
{
    public int MaxDegreeOfParallelism { get; set; } = 2;

    /// <summary>Sorguda description NULL/boşsa: Skip (dokunma, varsayılan) veya Clear (app description'ını boşalt).</summary>
    public EmptyDescriptionMode EmptyDescription { get; set; } = EmptyDescriptionMode.Skip;

    /// <summary>0 = sınırsız. Daha uzun açıklamalar Error olarak raporlanır ve yazılmaz.</summary>
    public int MaxDescriptionLength { get; set; } = 0;

    /// <summary>
    /// Emniyet sınırı: tek çalıştırmada bundan fazla app değişecekse hiçbir şey yazılmaz (0 = sınırsız).
    /// Sorgunun hatalı veri döndürmesi durumunda toplu yanlış güncellemeyi önler.
    /// </summary>
    public int MaxUpdatesPerRun { get; set; } = 200;

    /// <summary>Raporların yazılacağı klasör (göreli yol exe klasörüne göre çözülür).</summary>
    public string ReportFolder { get; set; } = "reports";

    /// <summary>
    /// EXECUTE modunda hiçbir app değişmediyse ve hata yoksa rapor yazma (periyodik çalıştırmada klasör dolmasın).
    /// DRY-RUN her zaman rapor yazar.
    /// </summary>
    public bool SkipReportWhenNothingChanged { get; set; } = true;

    /// <summary>EXECUTE modunda, değiştirilecek app'lerin eski description'larının JSON yedeği buraya yazılır (göreli yol exe klasörüne göre).</summary>
    public string BackupFolder { get; set; } = "backups";
}

public enum EmptyDescriptionMode
{
    Skip,
    Clear
}

public sealed class LoggingSettings
{
    public string LogFolder { get; set; } = "logs";
    public string MinimumLevel { get; set; } = "Information";
}

public static class AppPaths
{
    /// <summary>
    /// Göreli yolları exe klasörüne göre çözer. Görev Zamanlayıcı'da çalışma dizini System32 olabileceği için
    /// çalışma dizinine güvenilmez.
    /// </summary>
    public static string Resolve(string path) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
}

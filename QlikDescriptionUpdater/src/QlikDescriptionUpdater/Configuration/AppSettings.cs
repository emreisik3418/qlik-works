namespace QlikDescriptionUpdater.Configuration;

/// <summary>Root of appsettings.json.</summary>
public sealed class AppSettings
{
    public QlikSettings Qlik { get; set; } = new();
    public SourceSettings Source { get; set; } = new();
    public ProcessingSettings Processing { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();

    public void Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Qlik.Host)) errors.Add("Qlik:Host boş olamaz.");
        if (string.IsNullOrWhiteSpace(Qlik.ClientCertificatePath)) errors.Add("Qlik:ClientCertificatePath boş olamaz.");
        if (string.IsNullOrWhiteSpace(Qlik.UserDirectory) || string.IsNullOrWhiteSpace(Qlik.UserId))
            errors.Add("Qlik:UserDirectory ve Qlik:UserId boş olamaz.");
        if (string.IsNullOrWhiteSpace(Source.ConnectionString))
            errors.Add("Source:ConnectionString boş olamaz (tercihen ortam değişkeni: QDU_Source__ConnectionString).");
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
    /// <summary>Central node FQDN, ör. qlik.sirket.local (sertifikadaki ad ile aynı olmalı).</summary>
    public string Host { get; set; } = "";
    public int QrsPort { get; set; } = 4242;

    /// <summary>QMC'den export edilen client.pfx (private key içerir).</summary>
    public string ClientCertificatePath { get; set; } = "";
    /// <summary>pfx parolası. Tercihen ortam değişkeni ile verin: QDU_Qlik__ClientCertificatePassword</summary>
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

    /// <summary>Tercihen ortam değişkeni ile verin: QDU_Source__ConnectionString. Salt okuma yetkili bir kullanıcı önerilir.</summary>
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

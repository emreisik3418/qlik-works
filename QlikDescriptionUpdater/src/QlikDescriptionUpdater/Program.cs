using System.CommandLine;
using System.Text;
using Microsoft.Extensions.Configuration;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Credentials;
using QlikDescriptionUpdater.Processing;
using QlikDescriptionUpdater.Qlik;
using QlikDescriptionUpdater.Reporting;
using QlikDescriptionUpdater.Source;
using Serilog;
using Serilog.Events;

namespace QlikDescriptionUpdater;

public static class Program
{
    /// <summary>Zamanlanmış çalıştırmaların üst üste binmemesi için makine genelinde kilit.</summary>
    private const string SingleInstanceMutexName = @"Global\QlikDescriptionUpdater";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var outputOption = new Option<FileInfo?>("--output", "-o")
        {
            Description = "Sonuç raporu (.xlsx). Verilmezse Processing:ReportFolder altına zaman damgalı dosya yazılır."
        };
        var executeOption = new Option<bool>("--execute")
        {
            Description = "Gerçekten güncelle. Verilmezse DRY-RUN: sadece karşılaştırma ve rapor."
        };
        var yesOption = new Option<bool>("--yes", "-y")
        {
            Description = "'EVET' onayını atla (zamanlanmış görev için)."
        };
        var configOption = new Option<FileInfo?>("--config", "-c")
        {
            Description = "Alternatif appsettings.json yolu"
        };

        var root = new RootCommand("Qlik Sense (QSEoW) app description güncelleme aracı — kaynak sorgudaki AppId + Description değerlerini Qlik ile karşılaştırır, farklı olanları QRS'e yazar.")
        {
            outputOption, executeOption, yesOption, configOption
        };
        root.SetAction(async (parseResult, ct) => await RunAsync(
            parseResult.GetValue(outputOption), parseResult.GetValue(executeOption),
            parseResult.GetValue(yesOption), parseResult.GetValue(configOption), ct));

        // ---- ping: sertifika + QRS bağlantı testi
        var pConfig = new Option<FileInfo?>("--config", "-c") { Description = "Alternatif appsettings.json yolu" };
        var ping = new Command("ping", "Sbox, veritabanı ve QRS bağlantısını (sertifika dahil) test eder. Hiçbir şey değiştirmez.") { pConfig };
        ping.SetAction(async (parseResult, ct) => await PingAsync(parseResult.GetValue(pConfig), ct));
        root.Subcommands.Add(ping);

        return await root.Parse(args).InvokeAsync();
    }

    private static async Task<int> RunAsync(FileInfo? output, bool execute, bool yes, FileInfo? configFile, CancellationToken ct)
    {
        if (!TryLoadSettings(configFile, out var settings)) return (int)RunOutcome.Fatal;
        ConfigureLogging(settings.Logging, execute ? "execute" : "dryrun");

        using var mutex = new Mutex(initiallyOwned: false, SingleInstanceMutexName);
        var hasLock = false;
        try
        {
            try { hasLock = mutex.WaitOne(TimeSpan.Zero); }
            catch (AbandonedMutexException) { hasLock = true; } // önceki çalıştırma çöktü; kilidi devral

            if (!hasLock)
            {
                Log.Warning("Başka bir QlikDescriptionUpdater çalışması devam ediyor; bu çalıştırma atlandı.");
                return (int)RunOutcome.Aborted;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Console.CancelKeyPress += (_, e) =>
            {
                if (cts.IsCancellationRequested) return;
                e.Cancel = true;
                Log.Warning("İptal istendi; devam eden çağrılar tamamlanınca durulacak (zorla çıkmak için tekrar Ctrl+C).");
                cts.Cancel();
            };

            var source = CreateSource(settings);
            Log.Information("QlikDescriptionUpdater başladı. Mod={Mode}, Kaynak={Source}, QRS={Host}:{Port}, Kullanıcı={Dir}\\{User}",
                execute ? "EXECUTE" : "DRY-RUN", source.Describe(), settings.Qlik.Host, settings.Qlik.QrsPort,
                settings.Qlik.UserDirectory, settings.Qlik.UserId);

            using var certificates = new CertificateProvider(settings.Qlik);
            using var qrs = new QrsClient(settings.Qlik, certificates);

            var runner = new UpdateRunner(settings, source, source.Describe(), new QrsAppDescriptionStore(qrs), new ReportWriter());

            var outcome = await runner.RunAsync(new RunOptions(output?.FullName, execute, yes), cts.Token);
            Log.Information("Bitti: {Outcome}", outcome);
            return (int)outcome;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Beklenmeyen hata");
            return (int)RunOutcome.Fatal;
        }
        finally
        {
            if (hasLock) mutex.ReleaseMutex();
            await Log.CloseAndFlushAsync();
        }
    }

    private static async Task<int> PingAsync(FileInfo? configFile, CancellationToken ct)
    {
        if (!TryLoadSettings(configFile, out var settings)) return (int)RunOutcome.Fatal;
        ConfigureLogging(settings.Logging, "ping");
        var ok = true;
        try
        {
            var source = CreateSource(settings);
            var dbVersion = await source.TestConnectionAsync(ct);
            Log.Information("Veritabanı bağlantısı başarılı: {Provider} (kimlik: {CredentialSource}), sunucu sürümü {Version}",
                settings.Source.Provider, settings.Source.CredentialSource, dbVersion);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Veritabanı bağlantısı başarısız ({Provider})", settings.Source.Provider);
            ok = false;
        }

        try
        {
            using var certificates = new CertificateProvider(settings.Qlik);
            using var qrs = new QrsClient(settings.Qlik, certificates);
            var version = await qrs.GetAboutAsync(ct);
            Log.Information("QRS bağlantısı başarılı: {Host}:{Port}, sürüm {Version}", settings.Qlik.Host, settings.Qlik.QrsPort, version);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "QRS bağlantısı başarısız");
            ok = false;
        }

        try
        {
            return (int)(ok ? RunOutcome.Success : RunOutcome.Fatal);
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static SqlDescriptionSource CreateSource(AppSettings settings)
    {
        ICredentialProvider? credentials = settings.Source.CredentialSource == DbCredentialSource.Sbox
            ? new SboxCredentialProvider(settings.Sbox)
            : null;
        if (credentials is not null && !SboxCredentialProvider.IsProxyAvailable)
            Log.Warning("Sbox istemci sınıfları bu derlemede yok; tools\\generate-sbox-proxy.bat ile üretip yeniden derleyin.");
        return new SqlDescriptionSource(settings.Source, credentials);
    }

    private static bool TryLoadSettings(FileInfo? configFile, out AppSettings settings)
    {
        try
        {
            var builder = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory);
            builder.AddJsonFile(configFile?.FullName ?? "appsettings.json", optional: false, reloadOnChange: false);
            // Sunucuya özel ayarlar ve şifreler (Sbox:Password, Qlik:ClientCertificatePassword) için:
            // exe klasöründeki appsettings.local.json. Repoda yok (gitignore), publish üzerine yazmaz; varsa öncekileri ezer.
            builder.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);
            // İsteğe bağlı: ortam değişkenleri en son uygulanır (QDU_Sbox__Password vb.).
            builder.AddEnvironmentVariables("QDU_");

            settings = builder.Build().Get<AppSettings>() ?? new AppSettings();
            settings.Validate();
            return true;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Yapılandırma hatası: {ex.Message}");
            settings = new AppSettings();
            return false;
        }
    }

    private static void ConfigureLogging(LoggingSettings logging, string prefix)
    {
        var level = Enum.TryParse<LogEventLevel>(logging.MinimumLevel, ignoreCase: true, out var l) ? l : LogEventLevel.Information;
        // Zamanlanmış görevde çalışma dizini System32 olabilir → göreli yolu exe klasörüne göre çöz
        var folder = AppPaths.Resolve(logging.LogFolder);
        Directory.CreateDirectory(folder);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(level)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                restrictedToMinimumLevel: LogEventLevel.Information,
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                Path.Combine(folder, $"qlik-description-updater-{prefix}-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 90,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext} {AppId} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }
}

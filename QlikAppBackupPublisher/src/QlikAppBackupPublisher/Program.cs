using System.CommandLine;
using System.Text;
using Microsoft.Extensions.Configuration;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Credentials;
using QlikAppBackupPublisher.Input;
using QlikAppBackupPublisher.Processing;
using QlikAppBackupPublisher.Qlik;
using QlikAppBackupPublisher.Reporting;
using Serilog;
using Serilog.Events;

namespace QlikAppBackupPublisher;

public static class Program
{
    /// <summary>Zamanlanmış çalıştırmaların üst üste binmemesi için kilit dosyası (exe klasöründe).</summary>
    private const string LockFileName = "qlik-app-backup-publisher.lock";

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.InputEncoding = Encoding.UTF8;

        var root = new RootCommand(
            "Qlik Sense (QSEoW) app yedekleme + publish aracı. App'lerin datasız .qvf yedeğini Work node'undan alır, " +
            "Stream node'u üzerinden hedef stream'e publish eder. Varsayılan DRY-RUN.");

        // ---- excel: Excel listesi (kullanıcı + AppId)
        var input = new Option<FileInfo>("--input", "-i") { Description = "Kullanıcı + AppId listesi (.xlsx)", Required = true };
        var excel = new Command("excel", "Excel listesindeki app'leri yedekler ve ExcelJob:TargetStream'e publish eder.") { input };
        var excelOpts = CommonOptions.AddTo(excel);
        excel.SetAction(async (p, ct) => await RunJobAsync(JobKind.Excel, excelOpts.Read(p), p.GetValue(input), ct));
        root.Subcommands.Add(excel);

        // ---- leavers: SQL sorgusundan işten ayrılan kullanıcılar
        var leavers = new Command("leavers", "İşten ayrılan kullanıcıların (SQL) app'lerini yedekler ve LeaversJob:TargetStream'e publish eder.");
        var leaverOpts = CommonOptions.AddTo(leavers);
        leavers.SetAction(async (p, ct) => await RunJobAsync(JobKind.Leavers, leaverOpts.Read(p), null, ct));
        root.Subcommands.Add(leavers);

        // ---- ping
        var pingConfig = new Option<FileInfo?>("--config", "-c") { Description = "Alternatif appsettings.json yolu" };
        var ping = new Command("ping", "Sbox, veritabanı, sertifika, node tag'leri (Work/Stream) ve hedef stream'leri test eder. Hiçbir şey değiştirmez.") { pingConfig };
        ping.SetAction(async (p, ct) => await PingAsync(p.GetValue(pingConfig), ct));
        root.Subcommands.Add(ping);

        return await root.Parse(args).InvokeAsync();
    }

    private sealed record CommonValues(FileInfo? Output, bool Execute, bool Yes, bool Force, FileInfo? Config);

    private sealed class CommonOptions
    {
        private readonly Option<FileInfo?> _output = new("--output", "-o") { Description = "Sonuç raporu (.xlsx). Verilmezse Processing:ReportFolder altına yazılır." };
        private readonly Option<bool> _execute = new("--execute") { Description = "Gerçekten yedekle ve publish et. Verilmezse DRY-RUN (yalnızca plan + rapor)." };
        private readonly Option<bool> _yes = new("--yes", "-y") { Description = "'EVET' onayını atla (zamanlanmış görev için)." };
        private readonly Option<bool> _force = new("--force") { Description = "Daha önce işlenmiş app'leri (state dosyası) yeniden işle." };
        private readonly Option<FileInfo?> _config = new("--config", "-c") { Description = "Alternatif appsettings.json yolu" };

        public static CommonOptions AddTo(Command command)
        {
            var o = new CommonOptions();
            command.Options.Add(o._output);
            command.Options.Add(o._execute);
            command.Options.Add(o._yes);
            command.Options.Add(o._force);
            command.Options.Add(o._config);
            return o;
        }

        public CommonValues Read(ParseResult p) =>
            new(p.GetValue(_output), p.GetValue(_execute), p.GetValue(_yes), p.GetValue(_force), p.GetValue(_config));
    }

    private static async Task<int> RunJobAsync(JobKind job, CommonValues o, FileInfo? excelFile, CancellationToken ct)
    {
        if (!TryLoadSettings(o.Config, job, out var settings)) return (int)RunOutcome.Fatal;
        ConfigureLogging(settings.Logging, $"{job.ToString().ToLowerInvariant()}-{(o.Execute ? "execute" : "dryrun")}");

        using var instanceLock = SingleInstanceLock.TryAcquire(AppPaths.Resolve(LockFileName));
        try
        {
            if (instanceLock is null)
            {
                Log.Warning("Başka bir QlikAppBackupPublisher çalışması devam ediyor; bu çalıştırma atlandı.");
                return (int)RunOutcome.Aborted;
            }
            if (excelFile is not null && !excelFile.Exists)
            {
                Log.Error("Excel dosyası bulunamadı: {Path}", excelFile.FullName);
                return (int)RunOutcome.Fatal;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Console.CancelKeyPress += (_, e) =>
            {
                if (cts.IsCancellationRequested) return;
                e.Cancel = true;
                Log.Warning("İptal istendi; devam eden app tamamlanınca durulacak (zorla çıkmak için tekrar Ctrl+C).");
                cts.Cancel();
            };

            Log.Information("QlikAppBackupPublisher başladı. İş={Job}, Mod={Mode}, Central={Host}:{Port}",
                job, o.Execute ? "EXECUTE" : "DRY-RUN", settings.Qlik.Host, settings.Qlik.QrsPort);

            var identity = await ResolveIdentityAsync(settings, cts.Token);
            using var certificates = new CertificateProvider(settings.Qlik);
            using var clients = new NodeClients(settings.Qlik, certificates, identity);

            var nodes = await NodeResolver.ResolveAsync(clients.Get(settings.Qlik.Host), settings.Nodes, cts.Token);
            var exportNode = clients.Get(nodes.ExportHost);
            var publishNode = clients.Get(nodes.PublishHost);

            IWorkItemSource source;
            PublishJobSettings jobSettings;
            if (job == JobKind.Excel)
            {
                source = new ExcelWorkItemSource(excelFile!.FullName, settings.ExcelJob);
                jobSettings = settings.ExcelJob;
            }
            else
            {
                var leaverSource = new LeaverSource(settings.Database, settings.LeaversJob, CreateDbCredentials(settings));
                source = new LeaversWorkItemSource(leaverSource.ReadAsync, $"SQL: {leaverSource.Describe()}", settings.LeaversJob);
                jobSettings = settings.LeaversJob;
            }

            var runner = new JobRunner(job, jobSettings, settings.Processing, source, exportNode, publishNode, new ReportWriter());
            var outcome = await runner.RunAsync(new RunOptions(o.Output?.FullName, o.Execute, o.Yes, o.Force), cts.Token);
            Log.Information("Bitti: {Outcome}", outcome);
            return (int)outcome;
        }
        catch (OperationCanceledException)
        {
            Log.Warning("İptal edildi.");
            return (int)RunOutcome.Aborted;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Kritik hata; hiçbir app işlenmediyse güvenle tekrar çalıştırılabilir");
            return (int)RunOutcome.Fatal;
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    private static async Task<int> PingAsync(FileInfo? configFile, CancellationToken ct)
    {
        if (!TryLoadSettings(configFile, null, out var settings)) return (int)RunOutcome.Fatal;
        ConfigureLogging(settings.Logging, "ping");
        var ok = true;

        async Task Step(string name, Func<Task> action)
        {
            try { await action(); }
            catch (Exception ex)
            {
                Log.Error(ex, "{Step} BAŞARISIZ", name);
                ok = false;
            }
        }

        try
        {
            IReadOnlyList<LeaverRecord> sampleLeavers = [];
            await Step("Veritabanı / leavers sorgusu", async () =>
            {
                var source = new LeaverSource(settings.Database, settings.LeaversJob, CreateDbCredentials(settings));
                var probe = await source.ProbeAsync(sampleSize: 5, ct);
                Log.Information("Veritabanı OK: {Provider} (kimlik: {Cred}), sürüm {Version}, bağlanılan kullanıcı {DbUser}, roller: {Roles}",
                    settings.Database.Provider, settings.Database.CredentialSource, probe.ServerVersion, probe.SessionUser, probe.SessionRoles);
                Log.Information("Leavers sorgusu OK: {Count} satır. İlk kullanıcılar: {Sample}", probe.RowCount,
                    string.Join(", ", probe.Sample.Select(r => string.IsNullOrEmpty(r.UserDirectory) ? r.UserId : $"{r.UserDirectory}\\{r.UserId}")));
                sampleLeavers = probe.Sample;
            });

            QlikIdentity? identity = null;
            await Step("Servis kullanıcısı", async () =>
            {
                identity = await ResolveIdentityAsync(settings, ct);
            });
            if (identity is null) return (int)RunOutcome.Fatal;

            using var certificates = new CertificateProvider(settings.Qlik);
            using var clients = new NodeClients(settings.Qlik, certificates, identity);

            await Step("Central QRS", async () =>
            {
                var version = await clients.Get(settings.Qlik.Host).GetAboutAsync(ct);
                Log.Information("Central QRS OK: {Host}, sürüm {Version}", settings.Qlik.Host, version);
            });

            await Step("Node'lar", async () =>
            {
                var nodes = await NodeResolver.ResolveAsync(clients.Get(settings.Qlik.Host), settings.Nodes, ct);
                foreach (var (role, host) in new[] { ("Export (Work)", nodes.ExportHost), ("Publish (Stream)", nodes.PublishHost) })
                {
                    var version = await clients.Get(host).GetAboutAsync(ct);
                    Log.Information("{Role} node QRS OK: {Host}, sürüm {Version}", role, host, version);
                }

                var streams = await clients.Get(nodes.PublishHost).GetStreamsAsync(ct);
                foreach (var (jobName, target) in new[] { ("ExcelJob", settings.ExcelJob.TargetStream), ("LeaversJob", settings.LeaversJob.TargetStream) })
                {
                    if (string.IsNullOrWhiteSpace(target)) { Log.Warning("{Job}:TargetStream boş", jobName); continue; }
                    var stream = JobRunner.ResolveStream(streams, target);
                    Log.Information("{Job} hedef stream OK: {Stream} ({Id})", jobName, stream.Name, stream.Id);
                }

                // Sorgudan gelen kullanıcı adları Qlik'teki kullanıcı adlarıyla aynı mı (ör. sicil 9026098 ↔ Qlik N9026098)
                var dirs = settings.LeaversJob.EffectiveUserDirectories;
                var workNode = clients.Get(nodes.ExportHost);
                foreach (var row in sampleLeavers.Where(r => r.UserId.Length > 0))
                {
                    var userId = row.UserId.Contains('\\') ? row.UserId[(row.UserId.IndexOf('\\') + 1)..] : row.UserId;
                    var found = (await workNode.GetUsersByUserIdAsync(userId, ct))
                        .Where(u => dirs.Count == 0 || dirs.Contains(u.UserDirectory, StringComparer.OrdinalIgnoreCase)).ToList();
                    if (found.Count == 0)
                        Log.Warning("Sorgudaki '{UserId}' Qlik'te (dizinler: {Dirs}) kullanıcı olarak yok. USER_ID Qlik'teki kullanıcı adıyla aynı olmalı; " +
                                    "gerekirse sorguda dönüştürün (ör. 'N' || SICIL AS USER_ID).", userId, dirs.Count == 0 ? "tümü" : string.Join(", ", dirs));
                    else
                        Log.Information("Sorgudaki '{UserId}' Qlik'te bulundu: {Users}", userId, string.Join(", ", found));
                }
            });

            Log.Information(ok ? "PING: tüm kontroller başarılı." : "PING: bazı kontroller başarısız (yukarıdaki hatalara bakın).");
            return (int)(ok ? RunOutcome.Success : RunOutcome.Fatal);
        }
        finally
        {
            await Log.CloseAndFlushAsync();
        }
    }

    /// <summary>X-Qlik-User kimliği: Sbox'tan (DOMAIN\kullanici;sifre) veya appsettings'ten.</summary>
    private static async Task<QlikIdentity> ResolveIdentityAsync(AppSettings settings, CancellationToken ct)
    {
        if (settings.Qlik.IdentitySource == IdentitySource.Config)
        {
            var configured = QlikIdentity.Parse($"{settings.Qlik.UserDirectory}\\{settings.Qlik.UserId}", null);
            Log.Information("Servis kullanıcısı (appsettings): {User}", configured);
            return configured;
        }

        WarnIfNoSboxProxy();
        var credential = await new SboxCredentialProvider(settings.Sbox, settings.Sbox.ServiceUserTarget).GetAsync(ct);
        // Sertifika ile kimlik doğrulamada şifre kullanılmaz; yalnızca kullanıcı adı X-Qlik-User'a girer.
        var identity = QlikIdentity.Parse(credential.Username, settings.Qlik.UserDirectory);
        Log.Information("Servis kullanıcısı Sbox'tan alındı: {User}", identity);
        return identity;
    }

    private static ICredentialProvider? CreateDbCredentials(AppSettings settings)
    {
        if (settings.Database.CredentialSource != DbCredentialSource.Sbox) return null;
        WarnIfNoSboxProxy();
        return new SboxCredentialProvider(settings.Sbox, settings.Sbox.DbTarget);
    }

    private static void WarnIfNoSboxProxy()
    {
        if (!SboxCredentialProvider.IsProxyAvailable)
            Log.Warning("Sbox istemci sınıfları bu derlemede yok; tools\\generate-sbox-proxy.bat ile üretip yeniden derleyin.");
    }

    private static bool TryLoadSettings(FileInfo? configFile, JobKind? job, out AppSettings settings)
    {
        try
        {
            var builder = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory);
            builder.AddJsonFile(configFile?.FullName ?? "appsettings.json", optional: false, reloadOnChange: false);
            // Sunucuya özel ayarlar ve şifreler: exe klasöründeki appsettings.local.json (gitignore, publish ezmez)
            builder.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: false);
            builder.AddEnvironmentVariables("QABP_");

            settings = builder.Build().Get<AppSettings>() ?? new AppSettings();
            settings.Validate(job);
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
        var folder = AppPaths.Resolve(logging.LogFolder);
        Directory.CreateDirectory(folder);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Is(level)
            .Enrich.FromLogContext()
            .WriteTo.Console(
                restrictedToMinimumLevel: LogEventLevel.Information,
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                Path.Combine(folder, $"qlik-app-backup-publisher-{prefix}-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 90,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {Node} {AppId} {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
    }
}

/// <summary>Host başına tek QrsClient (central, Work ve Stream aynı host olabilir).</summary>
internal sealed class NodeClients(QlikSettings settings, CertificateProvider certificates, QlikIdentity identity) : IDisposable
{
    private readonly Dictionary<string, QrsClient> _clients = new(StringComparer.OrdinalIgnoreCase);

    public QrsClient Get(string host)
    {
        if (!_clients.TryGetValue(host, out var client))
            _clients[host] = client = new QrsClient(host, settings, certificates, identity);
        return client;
    }

    public void Dispose()
    {
        foreach (var c in _clients.Values) c.Dispose();
    }
}

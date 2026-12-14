using System.Text.Json;
using System.Text.Json.Nodes;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Input;
using QlikAppBackupPublisher.Models;
using QlikAppBackupPublisher.Qlik;
using QlikAppBackupPublisher.Reporting;
using Serilog;

namespace QlikAppBackupPublisher.Processing;

public sealed record RunOptions(string? OutputPath, bool Execute, bool Yes, bool Force);

public enum RunOutcome
{
    Success = 0,
    CompletedWithErrors = 1,
    Fatal = 2,
    Aborted = 3
}

/// <summary>
/// Ana akış: liste → planlama (DRY-RUN) → onay → her app için
/// Work node'undan datasız export (.qvf yedek) → Stream node'una import + publish (veya replace) → state kaydı → rapor.
/// </summary>
public sealed class JobRunner
{
    private readonly JobKind _job;
    private readonly PublishJobSettings _settings;
    private readonly ProcessingSettings _processing;
    private readonly IWorkItemSource _source;
    private readonly IExportNode _export;
    private readonly IPublishNode _publish;
    private readonly IReportWriter _report;
    private readonly Func<string?> _readLine;
    private readonly Func<DateTime> _now;
    private readonly ILogger _log = Log.ForContext<JobRunner>();

    public JobRunner(JobKind job, PublishJobSettings settings, ProcessingSettings processing, IWorkItemSource source,
        IExportNode export, IPublishNode publish, IReportWriter report,
        Func<string?>? readLine = null, Func<DateTime>? now = null)
    {
        _job = job;
        _settings = settings;
        _processing = processing;
        _source = source;
        _export = export;
        _publish = publish;
        _report = report;
        _readLine = readLine ?? Console.ReadLine;
        _now = now ?? (() => DateTime.Now);
    }

    public async Task<RunOutcome> RunAsync(RunOptions options, CancellationToken ct)
    {
        var started = _now();

        // ---- 1. hedef stream (Stream node)
        var stream = ResolveStream(await _publish.GetStreamsAsync(ct), _settings.TargetStream);
        var streamApps = await _publish.GetAppsInStreamAsync(stream.Id, ct);
        _log.Information("Hedef stream: {Stream} ({StreamId}), içinde {Count} app", stream.Name, stream.Id, streamApps.Count);

        // ---- 2. liste (Work node'undan app bilgileri)
        var items = await _source.LoadAsync(_export, ct);

        // ---- 3. planlama
        var ledger = ProcessedLedger.Load(Path.Combine(AppPaths.Resolve(_processing.StateFolder), $"processed-{_job.ToString().ToLowerInvariant()}.json"));
        Plan(items, stream, streamApps, ledger, options.Force, started);

        var planned = items.Where(i => i.Status == ItemStatus.Planned).ToList();
        _log.Information("Plan: {Planned} app işlenecek ({Publish} publish, {Replace} replace); {Skipped} atlandı, {Errors} hata",
            planned.Count, planned.Count(i => i.Action == PlannedAction.Publish), planned.Count(i => i.Action == PlannedAction.Replace),
            items.Count(i => i.Status == ItemStatus.Skipped), items.Count(i => i.Status == ItemStatus.Error));

        var summary = new RunSummary
        {
            Job = _job,
            Mode = options.Execute ? "EXECUTE" : "DRY-RUN",
            Source = _source.Describe(),
            ExportNode = _export.Host,
            PublishNode = _publish.Host,
            TargetStream = $"{stream.Name} ({stream.Id})",
            PublishMode = _settings.PublishMode,
            OwnerMode = _settings.OwnerMode,
            WhenTargetExists = _settings.WhenTargetExists,
            StartedAt = started,
            LedgerFile = ledger.FilePath,
            BackupFolder = AppPaths.Resolve(_processing.BackupFolder)
        };

        // ---- 4. emniyet sınırı
        if (_processing.MaxAppsPerRun > 0 && planned.Count > _processing.MaxAppsPerRun)
        {
            _log.Error("Emniyet sınırı: {Count} app işlenecek, sınır {Limit} (Processing:MaxAppsPerRun). Hiçbir şey yapılmadı.",
                planned.Count, _processing.MaxAppsPerRun);
            summary.Note = $"Emniyet sınırı aşıldı ({planned.Count} > {_processing.MaxAppsPerRun}); hiçbir şey yapılmadı.";
            WriteReport(options, items, summary, force: true);
            return RunOutcome.Fatal;
        }

        if (!options.Execute)
        {
            WriteReport(options, items, summary, force: true);
            _log.Information("DRY-RUN tamamlandı; hiçbir şey değiştirilmedi. Uygulamak için --execute.");
            return Outcome(items);
        }

        if (planned.Count == 0)
        {
            WriteReport(options, items, summary, force: false);
            _log.Information("İşlenecek app yok.");
            return Outcome(items);
        }

        // ---- 5. onay
        if (!options.Yes && !Confirm(planned, stream))
        {
            _log.Warning("Onay verilmedi; hiçbir şey yapılmadı.");
            return RunOutcome.Aborted;
        }

        // ---- 6. uygulama
        var cancelled = false;
        try
        {
            await Parallel.ForEachAsync(planned,
                new ParallelOptions { MaxDegreeOfParallelism = _processing.MaxDegreeOfParallelism, CancellationToken = ct },
                async (item, token) => await ProcessItemAsync(item, stream, ledger, token));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
            foreach (var item in planned.Where(i => i.Status == ItemStatus.Planned))
                item.SetResult(ItemStatus.Skipped, "İptal edildi, işlenmedi");
            _log.Warning("İptal edildi; kalan app'ler işlenmedi.");
        }

        summary.FinishedAt = _now();
        WriteReport(options, items, summary, force: false);

        _log.Information("Sonuç: {Done} tamamlandı, {Skipped} atlandı, {Errors} hata",
            items.Count(i => i.Status == ItemStatus.Done), items.Count(i => i.Status == ItemStatus.Skipped),
            items.Count(i => i.Status == ItemStatus.Error));
        return cancelled ? RunOutcome.Aborted : Outcome(items);
    }

    // ================================================================ planlama

    internal static QrsStream ResolveStream(IReadOnlyList<QrsStream> streams, string nameOrId)
    {
        var key = QlikNames.Normalize(nameOrId);
        if (Guid.TryParse(key, out var id))
            return streams.FirstOrDefault(s => s.Id == id)
                   ?? throw new InvalidOperationException($"Hedef stream bulunamadı (id): {id}. Servis kullanıcısının stream'i görme yetkisini kontrol edin.");

        var matches = streams.Where(s => QlikNames.AreEqual(s.Name, key)).ToList();
        if (matches.Count == 0)
        {
            // Türkçe karakter farkı (İ/I, Ş/S, ı/i ...) olabilir: tek bir aksan duyarsız eşleşme varsa onu kullan
            var loose = streams.Where(s => QlikNames.AreLooselyEqual(s.Name, key)).ToList();
            if (loose.Count == 1)
            {
                Log.Warning("Hedef stream '{Key}' birebir bulunamadı; Türkçe karakter farkıyla '{Name}' ({Id}) kullanılıyor. " +
                            "Karışıklık olmaması için TargetStream'e stream id'sini yazın.", key, loose[0].Name, loose[0].Id);
                return loose[0];
            }
            matches = loose;
        }

        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new InvalidOperationException(
                $"Hedef stream bulunamadı: '{key}' (karakterler: {QlikNames.Describe(key)}). " +
                $"Servis kullanıcısının gördüğü {streams.Count} stream içinde benzerleri: {SimilarStreams(streams, key)}. " +
                "Ad birebir eşleşmiyorsa TargetStream'e QMC'deki stream id'sini yazın."),
            _ => throw new InvalidOperationException(
                $"'{key}' adına uyan {matches.Count} stream var ({string.Join(", ", matches.Select(m => $"{m.Name} = {m.Id}"))}); TargetStream'e stream id'sini yazın.")
        };
    }

    private static string SimilarStreams(IReadOnlyList<QrsStream> streams, string key)
    {
        var words = QlikNames.Normalize(key).Split(' ', '_', '-').Where(w => w.Length >= 4).ToList();
        var similar = streams
            .Where(s => words.Any(w => s.Name.Contains(w, StringComparison.OrdinalIgnoreCase) ||
                                       QlikNames.AreLooselyEqual(s.Name, key) ||
                                       QlikNames.Normalize(s.Name).Split(' ', '_', '-').Any(x => QlikNames.AreLooselyEqual(x, w))))
            .Take(15)
            .Select(s => $"'{s.Name}' [{QlikNames.Describe(s.Name)}] = {s.Id}")
            .ToList();
        return similar.Count == 0 ? "(yok)" : string.Join("; ", similar);
    }

    /// <summary>Her açık kaydı Planned / Skipped / Error yapar (saf; Qlik'e yazmaz).</summary>
    internal void Plan(List<WorkItem> items, QrsStream stream, IReadOnlyList<QrsApp> streamApps, ProcessedLedger ledger, bool force, DateTime now)
    {
        var byName = streamApps
            .GroupBy(a => a.Name, QlikNames.Comparer)
            .ToDictionary(g => g.Key, g => g.ToList(), QlikNames.Comparer);
        var claimedNames = new Dictionary<string, int>(QlikNames.Comparer);
        var seenApps = new HashSet<Guid>();

        foreach (var item in items.Where(i => i.IsOpen))
        {
            var app = item.App;
            if (app is null) { item.SetResult(ItemStatus.Error, "App bilgisi yok"); continue; }

            if (!seenApps.Add(app.Id)) { item.SetResult(ItemStatus.Skipped, "Aynı app listede tekrar ediyor"); continue; }

            if (_settings.SkipAlreadyProcessed && !force && ledger.TryGet(app.Id, stream.Id, out var done))
            {
                item.SetResult(ItemStatus.Skipped,
                    $"Daha önce işlendi: {done.ProcessedAt:yyyy-MM-dd HH:mm} → '{done.TargetAppName}' ({done.TargetAppId}). Yeniden işlemek için --force");
                continue;
            }

            if (app.Stream?.Id == stream.Id) { item.SetResult(ItemStatus.Skipped, "App zaten hedef stream'de"); continue; }

            if (_settings.PublishMode == PublishMode.OriginalApp && app.Published)
            {
                item.SetResult(ItemStatus.Error,
                    $"App yayınlı (stream: {app.Stream?.Name}); OriginalApp modunda yalnızca yayınlanmamış app publish edilebilir. PublishMode=ImportedCopy kullanın.");
                continue;
            }

            if (_settings.PublishMode == PublishMode.ImportedCopy && _settings.OwnerMode == OwnerMode.Original &&
                (app.Owner is null || app.Owner.Id == Guid.Empty))
            {
                item.SetResult(ItemStatus.Error, "App sahibi okunamadı (OwnerMode=Original)");
                continue;
            }

            var name = NameTemplate.Render(_settings.NameTemplate, app, now);
            item.TargetName = name;

            byName.TryGetValue(name, out var existing);
            if (existing is { Count: > 0 })
            {
                switch (_settings.WhenTargetExists)
                {
                    case ExistingTargetMode.Skip:
                        item.SetResult(ItemStatus.Skipped, $"Hedef stream'de aynı isimde app var ({existing[0].Id}); WhenTargetExists=Skip");
                        continue;
                    case ExistingTargetMode.Replace when existing.Count > 1:
                        item.SetResult(ItemStatus.Error, $"Hedef stream'de '{name}' adında {existing.Count} app var; hangisinin değiştirileceği belirsiz");
                        continue;
                    case ExistingTargetMode.Replace:
                        item.ExistingTarget = existing[0];
                        item.Action = PlannedAction.Replace;
                        break;
                    default:
                        item.Action = PlannedAction.Publish;
                        break;
                }
            }
            else
            {
                item.Action = PlannedAction.Publish;
            }

            if (_settings.WhenTargetExists != ExistingTargetMode.CreateNew)
            {
                if (claimedNames.TryGetValue(name, out var otherRow))
                {
                    item.Action = PlannedAction.None;
                    item.ExistingTarget = null;
                    item.SetResult(ItemStatus.Error,
                        $"Aynı hedef isim ('{name}') bu çalıştırmada satır {otherRow} için de üretiliyor; NameTemplate'e {{OwnerUserId}} veya {{AppId}} ekleyin");
                    continue;
                }
                claimedNames[name] = item.SourceRow;
            }

            item.SetResult(ItemStatus.Planned, item.Action == PlannedAction.Replace
                ? $"Yedek alınacak, '{name}' ({item.ExistingTarget!.Id}) içeriği değiştirilecek"
                : $"Yedek alınacak, '{stream.Name}' stream'ine '{name}' olarak publish edilecek");
        }
    }

    // ================================================================ uygulama

    private async Task ProcessItemAsync(WorkItem item, QrsStream stream, ProcessedLedger ledger, CancellationToken ct)
    {
        var app = item.App!;
        using var _ = Serilog.Context.LogContext.PushProperty("AppId", app.Id);
        try
        {
            // 1. güncel durum (Work node)
            var fresh = await _export.GetAppAsync(app.Id, ct) ?? throw new InvalidOperationException("App artık Qlik'te yok");
            if (_settings.PublishMode == PublishMode.OriginalApp && fresh.Published)
                throw new InvalidOperationException($"App bu arada yayınlanmış (stream: {fresh.Stream?.Name})");

            // 2. datasız yedek (Work node)
            var file = BackupPath(fresh);
            _log.Information("Yedek alınıyor ({Node}): {AppName} ({AppId}) → {File}", _export.Host, fresh.Name, fresh.Id, file);
            item.BackupSize = await _export.ExportAppAsync(fresh.Id, file, skipData: true, ct);
            item.BackupFile = file;
            WriteBackupMetadata(file, fresh, item);

            // 3. publish / replace (Stream node)
            var resultId = _settings.PublishMode == PublishMode.ImportedCopy
                ? await PublishImportedCopyAsync(item, fresh, file, stream, ct)
                : await PublishOriginalAsync(item, fresh, stream, ct);

            item.ResultAppId = resultId;
            item.ProcessedAt = _now();
            item.SetResult(ItemStatus.Done, item.Action == PlannedAction.Replace
                ? $"Yedeklendi, '{item.TargetName}' içeriği değiştirildi"
                : $"Yedeklendi, '{stream.Name}' stream'ine publish edildi");

            try
            {
                await ledger.AddAsync(new LedgerEntry
                {
                    SourceAppId = fresh.Id,
                    SourceAppName = fresh.Name,
                    SourceOwner = fresh.Owner?.ToString() ?? "",
                    TargetStreamId = stream.Id,
                    TargetStreamName = stream.Name,
                    TargetAppId = resultId,
                    TargetAppName = item.TargetName ?? "",
                    Action = item.Action.ToString(),
                    BackupFile = file,
                    ProcessedAt = DateTimeOffset.Now
                }, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "State dosyası yazılamadı ({File}); app bir sonraki çalıştırmada yeniden işlenebilir", ledger.FilePath);
                item.Warnings.Add($"State dosyası yazılamadı: {ex.Message}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.SetResult(ItemStatus.Skipped, "İptal edildi" + (item.BackupFile is null ? "" : " (yedek alınmıştı)"));
            throw;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "İşlenemedi: {AppName} ({AppId})", app.Name, app.Id);
            item.SetResult(ItemStatus.Error, ex.Message);
        }
    }

    private async Task<Guid> PublishImportedCopyAsync(WorkItem item, QrsApp source, string file, QrsStream stream, CancellationToken ct)
    {
        QrsApp copy;
        try { copy = await _publish.UploadAppAsync(file, item.TargetName!, ct); }
        catch (QrsException ex) { throw new InvalidOperationException($"upload adımında hata ({_publish.Host}): {ex.Message}", ex); }
        item.ImportedCopyId = copy.Id;
        try
        {
            await WaitUntilVisibleAsync(copy.Id, ct);

            if (item.Action == PlannedAction.Replace)
            {
                var target = item.ExistingTarget!.Id;
                await Step("replace", () => _publish.ReplaceAppAsync(copy.Id, target, ct));
                // Kopya artık gereksiz; silinemezse yalnızca uyarı
                try { await _publish.DeleteAppAsync(copy.Id, CancellationToken.None); }
                catch (Exception ex) { item.Warnings.Add($"Geçici kopya silinemedi ({copy.Id}): {ex.Message}"); }
                return target;
            }

            if (_settings.OwnerMode == OwnerMode.Original && source.Owner is not null)
                await WithNotFoundRetryAsync("owner", () => _publish.ChangeAppOwnerAsync(copy.Id, source.Owner.Id, ct), ct);
            await PublishWithRetryAsync(copy.Id, stream, item.TargetName!, ct);
            return copy.Id;
        }
        catch
        {
            if (_processing.DeleteImportedCopyOnFailure)
            {
                try
                {
                    await _publish.DeleteAppAsync(copy.Id, CancellationToken.None);
                    _log.Warning("Hata sonrası import edilen kopya silindi: {CopyId}", copy.Id);
                }
                catch (Exception ex)
                {
                    _log.Error(ex, "Hata sonrası import edilen kopya silinemedi: {CopyId} (QMC'den elle silin)", copy.Id);
                    item.Warnings.Add($"Yetim kopya kaldı: {copy.Id}");
                }
            }
            else
            {
                item.Warnings.Add($"Import edilen kopya bırakıldı: {copy.Id}");
            }
            throw;
        }
    }

    private async Task<Guid> PublishOriginalAsync(WorkItem item, QrsApp source, QrsStream stream, CancellationToken ct)
    {
        if (item.Action == PlannedAction.Replace)
        {
            await Step("replace", () => _publish.ReplaceAppAsync(source.Id, item.ExistingTarget!.Id, ct));
            return item.ExistingTarget!.Id;
        }
        await PublishWithRetryAsync(source.Id, stream, item.TargetName!, ct);
        return source.Id;
    }

    // ---------------------------------------------------------------- Stream node yardımcıları

    /// <summary>Upload edilen app'in Stream node QRS'inde görünür olmasını bekler.</summary>
    private async Task WaitUntilVisibleAsync(Guid appId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(_processing.ImportVisibleTimeoutSeconds);
        var delay = TimeSpan.FromSeconds(Math.Max(0, _processing.PublishRetryDelaySeconds));
        while (true)
        {
            QrsApp? app = null;
            try { app = await _publish.GetAppAsync(appId, ct); }
            catch (QrsException ex) when (IsNotFound(ex)) { /* henüz yok */ }
            if (app is not null) return;
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"Import edilen app {appId} {_processing.ImportVisibleTimeoutSeconds} sn içinde Stream node'unda ({_publish.Host}) görünmedi.");
            _log.Information("Import edilen app {AppId} Stream node'unda henüz görünmüyor, bekleniyor...", appId);
            await Task.Delay(delay, ct);
        }
    }

    /// <summary>
    /// Publish'i "not found" hatalarında tekrar dener. Her denemeden önce app'in zaten hedef stream'de olup
    /// olmadığına bakılır; önceki deneme sunucuda başarılı olduysa ikinci kez publish edilmez.
    /// </summary>
    private Task PublishWithRetryAsync(Guid appId, QrsStream stream, string name, CancellationToken ct) =>
        WithNotFoundRetryAsync("publish", async () =>
        {
            var current = await _publish.GetAppAsync(appId, ct);
            if (current is { Published: true } && current.Stream?.Id == stream.Id)
            {
                _log.Information("App {AppId} zaten '{Stream}' stream'inde yayınlı; publish atlandı.", appId, stream.Name);
                return;
            }
            await _publish.PublishAppAsync(appId, stream.Id, name, ct);
        }, ct);

    private async Task WithNotFoundRetryAsync(string step, Func<Task> action, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await action();
                return;
            }
            catch (QrsException ex) when (IsNotFound(ex) && attempt < _processing.PublishRetryCount)
            {
                _log.Warning("{Step} adımı 'not found' aldı ({Attempt}/{Max}), {Delay} sn sonra tekrar denenecek: {Message}",
                    step, attempt + 1, _processing.PublishRetryCount, _processing.PublishRetryDelaySeconds, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(0, _processing.PublishRetryDelaySeconds)), ct);
            }
            catch (QrsException ex)
            {
                throw new InvalidOperationException($"{step} adımında hata ({_publish.Host}): {ex.Message}", ex);
            }
        }
    }

    private async Task Step(string step, Func<Task> action)
    {
        try { await action(); }
        catch (QrsException ex) { throw new InvalidOperationException($"{step} adımında hata ({_publish.Host}): {ex.Message}", ex); }
    }

    /// <summary>404 veya gövdesinde "not found" geçen 500 (QRS bazen 404'ü 500 içinde döndürüyor).</summary>
    internal static bool IsNotFound(QrsException ex) =>
        ex.StatusCode == System.Net.HttpStatusCode.NotFound ||
        (ex.StatusCode == System.Net.HttpStatusCode.InternalServerError &&
         ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// {BackupFolder}\{sicil}\{AppAdı}_{AppId}_{yyyyMMdd_HHmmss}.qvf — her kullanıcının tek bir klasörü olur
    /// (varsa yeniden kullanılır, ExportAppAsync içinde Directory.CreateDirectory), tüm yedekleri orada birikir.
    /// </summary>
    internal static string BackupPath(string backupFolder, QrsApp app, DateTime now)
    {
        var folder = Path.Combine(backupFolder, NameTemplate.SafeFileName(app.Owner?.UserId ?? "_sahipsiz", 60));
        return Path.Combine(folder, $"{NameTemplate.SafeFileName(app.Name)}_{app.Id:D}_{now:yyyyMMdd_HHmmss}.qvf");
    }

    private string BackupPath(QrsApp app) => BackupPath(AppPaths.Resolve(_processing.BackupFolder), app, _now());

    private void WriteBackupMetadata(string qvfFile, QrsApp app, WorkItem item)
    {
        try
        {
            var meta = new JsonObject
            {
                ["appId"] = app.Id.ToString("D"),
                ["appName"] = app.Name,
                ["owner"] = app.Owner?.ToString(),
                ["ownerName"] = app.Owner?.Name,
                ["published"] = app.Published,
                ["stream"] = app.Stream?.Name,
                ["modifiedDate"] = app.ModifiedDate.ToString("O"),
                ["exportedAt"] = DateTimeOffset.Now.ToString("O"),
                ["exportNode"] = _export.Host,
                ["skipData"] = true,
                ["job"] = _job.ToString(),
                ["sourceRow"] = item.SourceRow,
                ["inputUser"] = item.InputUser,
                ["fileSize"] = item.BackupSize
            };
            File.WriteAllText(Path.ChangeExtension(qvfFile, ".json"), meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Yedek bilgi dosyası yazılamadı: {File}", qvfFile);
        }
    }

    // ================================================================ yardımcılar

    private bool Confirm(List<WorkItem> planned, QrsStream stream)
    {
        Console.WriteLine();
        Console.WriteLine($"{planned.Count} app'in datasız yedeği alınıp '{stream.Name}' stream'ine işlenecek " +
                          $"(PublishMode={_settings.PublishMode}, export: {_export.Host}, publish: {_publish.Host}).");
        foreach (var item in planned.Take(15))
            Console.WriteLine($"  - {item.App!.Name} ({item.App.Owner}) → {item.TargetName} [{item.Action}]");
        if (planned.Count > 15) Console.WriteLine($"  ... ve {planned.Count - 15} app daha (ayrıntı DRY-RUN raporunda)");
        Console.Write("Devam etmek için EVET yazın: ");
        return string.Equals(_readLine()?.Trim(), "EVET", StringComparison.Ordinal);
    }

    private void WriteReport(RunOptions options, List<WorkItem> items, RunSummary summary, bool force)
    {
        var nothingHappened = items.All(i => i.Status is not (ItemStatus.Done or ItemStatus.Error));
        if (!force && _processing.SkipReportWhenNothingChanged && nothingHappened)
        {
            _log.Information("Değişiklik ve hata yok; rapor yazılmadı.");
            return;
        }

        summary.FinishedAt ??= _now();
        var path = options.OutputPath ?? Path.Combine(AppPaths.Resolve(_processing.ReportFolder),
            $"{_job.ToString().ToLowerInvariant()}_{(options.Execute ? "execute" : "dryrun")}_{summary.StartedAt:yyyyMMdd_HHmmss}.xlsx");
        try
        {
            _report.Write(path, items, summary);
            _log.Information("Rapor: {Path}", path);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Rapor yazılamadı: {Path}", path);
        }
    }

    private static RunOutcome Outcome(List<WorkItem> items) =>
        items.Any(i => i.Status == ItemStatus.Error) ? RunOutcome.CompletedWithErrors : RunOutcome.Success;
}

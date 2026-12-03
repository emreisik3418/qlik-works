using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Models;
using QlikDescriptionUpdater.Qlik;
using QlikDescriptionUpdater.Source;
using Serilog;

namespace QlikDescriptionUpdater.Processing;

public sealed record RunOptions(string? OutputPath, bool Execute, bool AssumeYes);

public enum RunOutcome
{
    Success = 0,
    CompletedWithErrors = 1,
    Fatal = 2,
    Aborted = 3
}

/// <summary>QRS'e erişen kısım; test için soyutlanmıştır.</summary>
public interface IAppDescriptionStore
{
    Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct);
    Task UpdateAppDescriptionAsync(Guid appId, string newDescription, string? expectedCurrent, CancellationToken ct);
}

public sealed class QrsAppDescriptionStore(QrsClient qrs) : IAppDescriptionStore
{
    public Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct) => qrs.GetAppAsync(appId, ct);
    public Task UpdateAppDescriptionAsync(Guid appId, string newDescription, string? expectedCurrent, CancellationToken ct) =>
        qrs.UpdateAppDescriptionAsync(appId, newDescription, expectedCurrent, ct);
}

/// <summary>Rapor yazıcı; test için soyutlanmıştır.</summary>
public interface IReportWriter
{
    void Write(string outputPath, IReadOnlyList<DescriptionRow> rows, string modeText, string sourceText);
}

/// <summary>
/// Akış: sorguyu çalıştır → doğrula → ön kontrol (QRS GET, karşılaştır) → emniyet sınırı → özet + onay
/// → (execute) yedek + PUT → rapor.
/// </summary>
public sealed class UpdateRunner
{
    private readonly AppSettings _settings;
    private readonly IDescriptionSource _source;
    private readonly string _sourceText;
    private readonly IAppDescriptionStore _store;
    private readonly IReportWriter _reportWriter;
    private readonly Func<string?> _readConfirmation;
    private readonly ILogger _log = Log.ForContext<UpdateRunner>();

    public UpdateRunner(AppSettings settings, IDescriptionSource source, string sourceText, IAppDescriptionStore store,
        IReportWriter reportWriter, Func<string?>? readConfirmation = null)
    {
        _settings = settings;
        _source = source;
        _sourceText = sourceText;
        _store = store;
        _reportWriter = reportWriter;
        _readConfirmation = readConfirmation ?? Console.ReadLine;
    }

    public async Task<RunOutcome> RunAsync(RunOptions options, CancellationToken ct)
    {
        // ---- Kaynak: sorgu. Okunamazsa hiçbir şey yapılmaz.
        IReadOnlyList<SourceRecord> records;
        try
        {
            records = await _source.ReadAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return RunOutcome.Aborted;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Kaynak sorgu çalıştırılamadı; hiçbir app değiştirilmedi.");
            return RunOutcome.Fatal;
        }

        var rows = RowValidator.Validate(records, _settings.Processing);
        _log.Information("Kaynak: {Total} kayıt ({Valid} geçerli, {Invalid} hatalı/atlanan)",
            rows.Count, rows.Count(r => r.IsValid), rows.Count(r => !r.IsValid));

        var outcome = RunOutcome.Success;
        try
        {
            var valid = rows.Where(r => r.IsValid).ToList();
            _log.Information("Ön kontrol: {Count} app, paralellik {Dop}", valid.Count, _settings.Processing.MaxDegreeOfParallelism);
            await ForEachAsync(valid, PreflightAsync, ct);

            Console.WriteLine(BuildSummary(rows, options.Execute ? "EXECUTE — ön kontrol" : "DRY-RUN"));

            var toUpdate = rows.Where(r => r.IsActionable).ToList();
            var limit = _settings.Processing.MaxUpdatesPerRun;
            var overLimit = limit > 0 && toUpdate.Count > limit;
            if (overLimit)
                _log.Warning("Emniyet sınırı: {Count} app değişecek, sınır {Limit} (Processing:MaxUpdatesPerRun). " +
                             "Sorgu sonucunu kontrol edin; beklenen bir toplu değişiklikse sınırı geçici olarak artırın " +
                             "(ör. QDU_Processing__MaxUpdatesPerRun={Count}).", toUpdate.Count, limit, toUpdate.Count);

            if (!options.Execute)
            {
                _log.Information("DRY-RUN tamamlandı; hiçbir şey değiştirilmedi. Gerçek güncelleme için --execute kullanın.");
            }
            else if (toUpdate.Count == 0)
            {
                _log.Information("Güncellenecek app yok; Qlik'teki açıklamalar sorgu sonucuyla aynı.");
            }
            else if (overLimit)
            {
                foreach (var r in toUpdate)
                    r.SetResult(RowStatus.Skipped, $"Emniyet sınırı aşıldı ({toUpdate.Count} > {limit}); hiçbir app güncellenmedi");
                outcome = RunOutcome.Fatal;
            }
            else
            {
                if (!options.AssumeYes && !Confirm(toUpdate.Count))
                {
                    _log.Warning("Kullanıcı onay vermedi; hiçbir şey değiştirilmedi.");
                    foreach (var r in toUpdate) r.SetResult(RowStatus.Skipped, "Kullanıcı onay vermedi");
                    outcome = RunOutcome.Aborted;
                }
                else
                {
                    // Herhangi bir PUT'tan önce eski açıklamaları yedekle; yedek yazılamazsa hiçbir şey değiştirme.
                    var backupPath = WriteBackup(toUpdate);
                    _log.Information("EXECUTE: {Count} app güncellenecek. Eski açıklamaların yedeği: {Backup}", toUpdate.Count, backupPath);
                    await ForEachAsync(toUpdate, UpdateAsync, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Warning("İşlem iptal edildi (Ctrl+C). Tamamlanan satırlar raporlanacak.");
            outcome = RunOutcome.Aborted;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Çalıştırma durduruldu");
            outcome = RunOutcome.Fatal;
        }
        finally
        {
            foreach (var r in rows)
            {
                if (r.Status == RowStatus.Pending)
                    r.SetResult(RowStatus.Skipped, "İşlenmedi (iptal veya hata)");
                else if (options.Execute && r.Status == RowStatus.WouldUpdate)
                    r.SetResult(outcome == RunOutcome.Aborted ? RowStatus.Skipped : RowStatus.Error,
                        outcome == RunOutcome.Aborted ? "İşlenmedi (iptal)" : "İşlenmedi (çalıştırma durduruldu)");
            }

            if (options.Execute) Console.WriteLine(BuildSummary(rows, "SONUÇ"));
            WriteReport(options, rows, ref outcome);
        }

        if (outcome == RunOutcome.Success && rows.Any(r => r.Status == RowStatus.Error))
            outcome = RunOutcome.CompletedWithErrors;
        return outcome;
    }

    // ---------------------------------------------------------------- adımlar

    internal async Task PreflightAsync(DescriptionRow row, CancellationToken ct)
    {
        using var _ = Serilog.Context.LogContext.PushProperty("AppId", row.AppId);
        try
        {
            var app = await _store.GetAppAsync(row.AppId, ct);
            if (app is null)
            {
                row.SetResult(RowStatus.Error, "App bulunamadı (QRS 404)");
                return;
            }

            row.AppName = app.Name;
            row.AppPublished = app.Published;
            row.StreamName = app.Stream?.Name;
            row.AppOwner = app.Owner?.ToString();
            row.OldDescription = app.Description ?? "";

            if (DescriptionText.AreEqual(app.Description, row.NewDescription))
                row.SetResult(RowStatus.Unchanged, "Description zaten aynı");
            else
                row.SetResult(RowStatus.WouldUpdate,
                    $"'{DescriptionText.Preview(app.Description, 40)}' → '{DescriptionText.Preview(row.NewDescription, 40)}'");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.Warning(ex, "Ön kontrol başarısız: app {AppId}", row.AppId);
            row.SetResult(RowStatus.Error, $"Ön kontrol hatası: {ex.Message}");
        }
    }

    internal async Task UpdateAsync(DescriptionRow row, CancellationToken ct)
    {
        using var _ = Serilog.Context.LogContext.PushProperty("AppId", row.AppId);
        try
        {
            await _store.UpdateAppDescriptionAsync(row.AppId, row.NewDescription, row.OldDescription, ct);
            row.SetResult(RowStatus.Updated, "Güncellendi");
        }
        catch (DescriptionChangedException ex)
        {
            if (DescriptionText.AreEqual(ex.CurrentDescription, row.NewDescription))
                row.SetResult(RowStatus.Unchanged, "Description bu arada başka biri tarafından zaten aynı değere getirilmiş");
            else
                row.SetResult(RowStatus.Skipped,
                    $"Ön kontrolden sonra Qlik'te değişti, üzerine yazılmadı (şu an: '{DescriptionText.Preview(ex.CurrentDescription, 40)}')");
        }
        catch (QrsException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            row.SetResult(RowStatus.Error, "Çakışma (409): app bu sırada değiştirildi; bir sonraki çalıştırmada tekrar denenecek");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.Error(ex, "Güncelleme başarısız: app {AppId}", row.AppId);
            row.SetResult(RowStatus.Error, $"Güncelleme hatası: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- yardımcılar

    private void WriteReport(RunOptions options, IReadOnlyList<DescriptionRow> rows, ref RunOutcome outcome)
    {
        var nothingHappened = outcome == RunOutcome.Success &&
                              !rows.Any(r => r.Status is RowStatus.Updated or RowStatus.Error);
        if (options.Execute && options.OutputPath is null && _settings.Processing.SkipReportWhenNothingChanged && nothingHappened)
        {
            _log.Information("Değişiklik ve hata yok; rapor yazılmadı (Processing:SkipReportWhenNothingChanged).");
            return;
        }

        var outputPath = options.OutputPath
                         ?? DefaultOutputPath(AppPaths.Resolve(_settings.Processing.ReportFolder), options.Execute);
        try
        {
            _reportWriter.Write(outputPath, rows, options.Execute ? "EXECUTE" : "DRY-RUN", _sourceText);
            Console.WriteLine($"Rapor: {Path.GetFullPath(outputPath)}");
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Rapor yazılamadı: {Output}", outputPath);
            outcome = RunOutcome.Fatal;
        }
    }

    internal static string DefaultOutputPath(string reportFolder, bool execute) =>
        Path.Combine(reportFolder, $"description_update_{(execute ? "execute" : "dryrun")}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx");

    private string WriteBackup(IReadOnlyList<DescriptionRow> rows)
    {
        var folder = AppPaths.Resolve(_settings.Processing.BackupFolder);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"descriptions_{DateTime.Now:yyyyMMdd_HHmmss_fff}.json");

        var payload = rows.Select(r => new
        {
            appId = r.AppId,
            appName = r.AppName,
            oldDescription = r.OldDescription,
            newDescription = r.NewDescription
        });
        var json = JsonSerializer.Serialize(new { createdAt = DateTimeOffset.Now, source = _sourceText, items = payload },
            new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    private bool Confirm(int count)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"{count} app'in description'ı değiştirilecek (eski değerler yedeklenecek).");
        Console.Write("Devam etmek için büyük harflerle EVET yazın: ");
        Console.ResetColor();
        return string.Equals(_readConfirmation()?.Trim(), "EVET", StringComparison.Ordinal);
    }

    internal static string BuildSummary(IReadOnlyList<DescriptionRow> rows, string title)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"=== {title} ===");
        foreach (var s in new[] { RowStatus.WouldUpdate, RowStatus.Updated, RowStatus.Unchanged, RowStatus.Skipped, RowStatus.Error })
        {
            var n = rows.Count(r => r.Status == s);
            if (n > 0) sb.AppendLine($"  {s,-12} {n,6}");
        }
        sb.AppendLine($"  {"Toplam",-12} {rows.Count,6}");
        return sb.ToString();
    }

    private Task ForEachAsync(IReadOnlyList<DescriptionRow> rows, Func<DescriptionRow, CancellationToken, Task> body, CancellationToken ct) =>
        Parallel.ForEachAsync(rows,
            new ParallelOptions { MaxDegreeOfParallelism = _settings.Processing.MaxDegreeOfParallelism, CancellationToken = ct },
            async (r, t) => await body(r, t));
}

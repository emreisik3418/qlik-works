using System.Text;
using ClosedXML.Excel;
using QlikSheetCleaner.Configuration;
using QlikSheetCleaner.Processing;
using Serilog;

namespace QlikSheetCleaner.Restore;

public sealed record RestoreOptions(string InputPath, string OutputPath, bool Execute, bool AssumeYes);

/// <summary>Akış: yedekleri oku → ön kontrol (QRS) → özet + onay → (execute) geri yükle → rapor.</summary>
public sealed class RestoreRunner
{
    public static readonly string[] Columns =
    [
        "Source", "AppId", "AppName", "SheetId", "SheetTitle", "Owner", "WasPublished",
        "BackupCreatedAt", "Status", "Reason", "CreatedAs", "ProcessedAt"
    ];

    private readonly AppSettings _settings;
    private readonly RestoreInputReader _reader;
    private readonly RestoreService _service;
    private readonly Func<string?> _readConfirmation;
    private readonly ILogger _log = Log.ForContext<RestoreRunner>();

    public RestoreRunner(AppSettings settings, RestoreInputReader reader, RestoreService service, Func<string?>? readConfirmation = null)
    {
        _settings = settings;
        _reader = reader;
        _service = service;
        _readConfirmation = readConfirmation ?? Console.ReadLine;
    }

    public static string DefaultOutputPath(string inputPath, bool execute)
    {
        var mode = execute ? "execute" : "dryrun";
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        if (Directory.Exists(inputPath))
            return Path.Combine(Path.GetFullPath(inputPath), $"restore_result_{mode}_{stamp}.xlsx");
        var dir = Path.GetDirectoryName(Path.GetFullPath(inputPath))!;
        return Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(inputPath)}_restore_{mode}_{stamp}.xlsx");
    }

    public async Task<RunOutcome> RunAsync(RestoreOptions options, CancellationToken ct)
    {
        if (string.Equals(Path.GetFullPath(options.InputPath), Path.GetFullPath(options.OutputPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("--output girdi dosyası ile aynı olamaz.");

        var items = _reader.Read(options.InputPath);
        var outcome = RunOutcome.Success;

        try
        {
            var groups = items.Where(i => i.IsReady).GroupBy(i => i.AppId).ToList();
            await Parallel.ForEachAsync(groups,
                new ParallelOptions { MaxDegreeOfParallelism = _settings.Processing.MaxDegreeOfParallelism, CancellationToken = ct },
                async (g, t) => await _service.PreflightAppAsync(g.Key, g.ToList(), options.Execute, t));

            Console.WriteLine(BuildSummary("GERİ YÜKLEME ÖN KONTROL ÖZETİ", items, options.Execute));

            var toRestore = items.Count(i => i.Status == RestoreStatus.WouldRestore);

            if (!options.Execute)
            {
                _log.Information("DRY-RUN tamamlandı; hiçbir şey geri yüklenmedi. Gerçek geri yükleme için --execute kullanın.");
            }
            else if (toRestore == 0)
            {
                _log.Information("Geri yüklenecek sheet yok.");
            }
            else
            {
                if (!options.AssumeYes && !Confirm(toRestore))
                {
                    _log.Warning("Kullanıcı onay vermedi; hiçbir şey geri yüklenmedi.");
                    foreach (var i in items.Where(i => i.Status == RestoreStatus.WouldRestore))
                        i.SetResult(RestoreStatus.Skipped, "Kullanıcı onay vermedi");
                    outcome = RunOutcome.Aborted;
                    return outcome;
                }

                var work = items.Where(i => i.Status == RestoreStatus.WouldRestore).GroupBy(i => i.AppId).ToList();
                await Parallel.ForEachAsync(work,
                    new ParallelOptions { MaxDegreeOfParallelism = _settings.Processing.MaxDegreeOfParallelism, CancellationToken = ct },
                    async (g, t) => await _service.RestoreAppAsync(g.Key, g.ToList(), t));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _log.Warning("İşlem iptal edildi (Ctrl+C). Tamamlanan satırlar raporlanacak.");
            outcome = RunOutcome.Aborted;
        }
        finally
        {
            foreach (var i in items)
            {
                if (i.Status == RestoreStatus.Pending)
                    i.SetResult(RestoreStatus.Skipped, "İşlenmedi (iptal)");
                else if (options.Execute && i.Status == RestoreStatus.WouldRestore)
                    i.SetResult(ct.IsCancellationRequested ? RestoreStatus.Skipped : RestoreStatus.Error,
                        ct.IsCancellationRequested ? "İşlenmedi (iptal)" : "İşlenmedi (beklenmeyen durum)");
            }

            try
            {
                WriteReport(options.OutputPath, items, options.Execute ? "EXECUTE" : "DRY-RUN");
                _log.Information("Rapor yazıldı: {Output}", options.OutputPath);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Rapor yazılamadı: {Output}", options.OutputPath);
                outcome = RunOutcome.Fatal;
            }

            Console.WriteLine(BuildSummary("GERİ YÜKLEME SONUÇ ÖZETİ", items, options.Execute));
            Console.WriteLine($"Rapor: {Path.GetFullPath(options.OutputPath)}");
        }

        if (outcome == RunOutcome.Success && items.Any(i => i.Status == RestoreStatus.Error))
            outcome = RunOutcome.CompletedWithErrors;
        return outcome;
    }

    private bool Confirm(int count)
    {
        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.WriteLine($"{count} sheet geri yüklenecek.");
        Console.Write("Devam etmek için büyük harflerle EVET yazın: ");
        Console.ResetColor();
        return string.Equals(_readConfirmation()?.Trim(), "EVET", StringComparison.Ordinal);
    }

    private static string BuildSummary(string title, IReadOnlyList<RestoreItem> items, bool execute)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"==================== {title} ====================");
        sb.AppendLine($"Mod           : {(execute ? "EXECUTE" : "DRY-RUN (hiçbir şey değişmez)")}");
        sb.AppendLine($"Toplam kayıt  : {items.Count}");
        foreach (var st in new[] { RestoreStatus.WouldRestore, RestoreStatus.Restored, RestoreStatus.Skipped, RestoreStatus.Error })
            sb.AppendLine($"{st,-14}: {items.Count(i => i.Status == st)}");

        var reasons = items.Where(i => i.Status is RestoreStatus.Error or RestoreStatus.Skipped)
            .GroupBy(i => $"{i.Status}: {(i.Reason.Length > 90 ? i.Reason[..90] + "…" : i.Reason)}")
            .OrderByDescending(g => g.Count()).Take(10).ToList();
        if (reasons.Count > 0)
        {
            sb.AppendLine("En sık atlama/hata nedenleri:");
            foreach (var g in reasons) sb.AppendLine($"  {g.Count(),5} × {g.Key}");
        }
        sb.AppendLine(new string('=', title.Length + 42));
        return sb.ToString();
    }

    private static void WriteReport(string path, IReadOnlyList<RestoreItem> items, string mode)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Restore");
        for (var c = 0; c < Columns.Length; c++)
        {
            ws.Cell(1, c + 1).Value = Columns[c];
            ws.Cell(1, c + 1).Style.Font.Bold = true;
            ws.Cell(1, c + 1).Style.Fill.BackgroundColor = XLColor.LightGray;
        }

        var r = 2;
        foreach (var i in items)
        {
            ws.Cell(r, 1).Value = i.Source;
            ws.Cell(r, 2).Value = i.AppId == Guid.Empty ? "" : i.AppId.ToString();
            ws.Cell(r, 3).Value = i.AppName ?? "";
            ws.Cell(r, 4).Value = i.EngineObjectId;
            ws.Cell(r, 5).Value = i.Title ?? "";
            ws.Cell(r, 6).Value = i.Owner?.ToString() ?? "";
            ws.Cell(r, 7).Value = i.WasPublished;
            if (i.BackupCreatedAt is { } created)
            {
                ws.Cell(r, 8).Value = created.LocalDateTime;
                ws.Cell(r, 8).Style.DateFormat.Format = "yyyy-MM-dd HH:mm:ss";
            }
            ws.Cell(r, 9).Value = i.Status == RestoreStatus.Pending ? "" : i.Status.ToString();
            ws.Cell(r, 9).Style.Fill.BackgroundColor = i.Status switch
            {
                RestoreStatus.Restored => XLColor.LightGreen,
                RestoreStatus.WouldRestore => XLColor.LightYellow,
                RestoreStatus.Skipped => XLColor.LightBlue,
                RestoreStatus.Error => XLColor.Salmon,
                _ => XLColor.NoColor
            };
            ws.Cell(r, 10).Value = i.Reason;
            ws.Cell(r, 11).Value = i.CreatedAs?.ToString() ?? "";
            if (i.ProcessedAt is { } at)
            {
                ws.Cell(r, 12).Value = at.LocalDateTime;
                ws.Cell(r, 12).Style.DateFormat.Format = "yyyy-MM-dd HH:mm:ss";
            }
            r++;
        }

        ws.Cell(r + 1, 1).Value = $"Mod: {mode}";
        ws.Columns().AdjustToContents(1, Math.Min(r, 500));
        wb.SaveAs(path);
    }
}

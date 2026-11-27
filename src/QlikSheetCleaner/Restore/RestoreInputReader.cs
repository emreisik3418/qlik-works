using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using QlikSheetCleaner.Configuration;
using QlikSheetCleaner.Excel;
using QlikSheetCleaner.Qlik;
using Serilog;

namespace QlikSheetCleaner.Restore;

/// <summary>
/// Geri yükleme girdisini okur:
/// - tek bir JSON yedek dosyası,
/// - JSON yedekleri içeren bir klasör (alt klasörler dahil),
/// - silme raporu (*_result_execute_*.xlsx): Status = Deleted ve BackupPath dolu satırlar.
/// Aynı sheet için birden fazla yedek varsa en yenisi kullanılır.
/// </summary>
public sealed class RestoreInputReader
{
    private readonly ExcelSettings _excel;
    private readonly ILogger _log = Log.ForContext<RestoreInputReader>();

    public RestoreInputReader(ExcelSettings excel) => _excel = excel;

    public List<RestoreItem> Read(string path)
    {
        List<RestoreItem> items;
        if (Directory.Exists(path))
        {
            items = Directory.EnumerateFiles(path, "*.json", SearchOption.AllDirectories)
                .Where(f => !f.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                .Select(f => FromJsonFile(f, f, silentIfNotBackup: true))
                .OfType<RestoreItem>()
                .ToList();
        }
        else if (File.Exists(path) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            items = [FromJsonFile(path, path, silentIfNotBackup: false)!];
        }
        else if (File.Exists(path) && path.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            items = FromReport(path);
        }
        else
        {
            throw new FileNotFoundException("Girdi bulunamadı veya desteklenmiyor (.json dosyası, klasör ya da .xlsx rapor olmalı).", path);
        }

        MarkOlderDuplicates(items);
        _log.Information("Geri yükleme girdisi okundu: {Count} kayıt ({Ready} işlenecek)", items.Count, items.Count(i => i.IsReady));
        return items;
    }

    private List<RestoreItem> FromReport(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var workbook = new XLWorkbook(stream);
        var ws = ExcelReader.GetWorksheet(workbook, _excel.SheetName);
        var (headerRow, _, _) = ExcelReader.FindHeader(ws, _excel);

        int? statusCol = null, backupCol = null;
        foreach (var cell in ws.Row(headerRow).CellsUsed())
        {
            var text = ExcelReader.CellText(cell);
            if (text.Equals("Status", StringComparison.OrdinalIgnoreCase)) statusCol = cell.Address.ColumnNumber;
            if (text.Equals("BackupPath", StringComparison.OrdinalIgnoreCase)) backupCol = cell.Address.ColumnNumber;
        }
        if (statusCol is null || backupCol is null)
            throw new InvalidOperationException("Rapor dosyasında 'Status' ve 'BackupPath' kolonları bulunamadı. Silme aracının ürettiği rapor dosyasını verin.");

        var items = new List<RestoreItem>();
        var lastRow = ws.LastRowUsed()?.RowNumber() ?? headerRow;
        var skippedNotDeleted = 0;

        for (var r = headerRow + 1; r <= lastRow; r++)
        {
            var status = ExcelReader.CellText(ws.Cell(r, statusCol.Value));
            var backup = ExcelReader.CellText(ws.Cell(r, backupCol.Value));
            if (!status.Equals("Deleted", StringComparison.OrdinalIgnoreCase) || backup.Length == 0)
            {
                skippedNotDeleted++;
                continue;
            }

            var source = $"rapor satır {r}";
            if (backup.EndsWith(".qvf", StringComparison.OrdinalIgnoreCase))
            {
                var qvfItem = new RestoreItem { Source = source, BackupFile = backup };
                qvfItem.SetResult(RestoreStatus.Skipped, "Senaryo A (.qvf yedeği): QMC'den import ederek elle geri yükleyin (README §9)");
                items.Add(qvfItem);
                continue;
            }

            items.Add(FromJsonFile(backup, source, silentIfNotBackup: false)!);
        }

        _log.Information("Rapordan {Count} silinmiş satır alındı ({Other} satır Deleted değil veya yedeksiz, atlandı)", items.Count, skippedNotDeleted);
        return items;
    }

    /// <summary>JSON yedek dosyasını okur. Yedek dosyası değilse ve silentIfNotBackup ise null.</summary>
    internal RestoreItem? FromJsonFile(string file, string source, bool silentIfNotBackup)
    {
        var item = new RestoreItem { Source = source, BackupFile = file };
        try
        {
            if (!File.Exists(file))
            {
                item.SetResult(RestoreStatus.Error, $"Yedek dosyası bulunamadı: {file}");
                return item;
            }

            var root = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
            if (root is null || root["backupFormatVersion"] is null || root["propertyTree"] is null)
            {
                if (silentIfNotBackup)
                {
                    _log.Debug("Yedek dosyası değil, atlandı: {File}", file);
                    return null;
                }
                item.SetResult(RestoreStatus.Error, "Dosya QlikSheetCleaner JSON yedeği değil");
                return item;
            }

            item.AppId = Guid.Parse(root["appId"]!.GetValue<string>());
            item.AppName = root["appName"]?.GetValue<string>();
            item.EngineObjectId = root["engineObjectId"]!.GetValue<string>();
            item.OriginalQrsObjectId = Guid.TryParse(root["qrsObjectId"]?.GetValue<string>(), out var q) ? q : null;
            item.Title = root["title"]?.GetValue<string>();
            item.WasPublished = root["published"] is JsonValue pv && pv.TryGetValue<bool>(out var pub) && pub;
            item.BackupCreatedAt = DateTimeOffset.TryParse(root["createdAt"]?.GetValue<string>(), out var c) ? c : null;
            item.PropertyTree = root["propertyTree"];

            var dir = root["owner"]?["userDirectory"]?.GetValue<string>();
            var uid = root["owner"]?["userId"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(uid))
            {
                item.SetResult(RestoreStatus.Error, "Yedekte owner bilgisi yok");
                return item;
            }
            item.Owner = new QlikIdentity(dir, uid);

            var info = item.PropertyTree?["qProperty"]?["qInfo"];
            var type = info?["qType"]?.GetValue<string>();
            var qId = info?["qId"]?.GetValue<string>();
            if (!string.Equals(type, "sheet", StringComparison.OrdinalIgnoreCase))
            {
                item.SetResult(RestoreStatus.Error, $"Yedekteki nesne sheet değil (qType={type})");
                return item;
            }
            if (!string.Equals(qId, item.EngineObjectId, StringComparison.OrdinalIgnoreCase))
            {
                item.SetResult(RestoreStatus.Error, $"Yedek tutarsız: qInfo.qId ({qId}) ≠ engineObjectId ({item.EngineObjectId})");
                return item;
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException or IOException or ArgumentNullException or NullReferenceException)
        {
            item.SetResult(RestoreStatus.Error, $"Yedek dosyası okunamadı: {ex.Message}");
        }
        return item;
    }

    private static void MarkOlderDuplicates(List<RestoreItem> items)
    {
        foreach (var group in items.Where(i => i.IsReady)
                     .GroupBy(i => (i.AppId, Id: i.EngineObjectId.ToLowerInvariant()))
                     .Where(g => g.Count() > 1))
        {
            var newest = group.OrderByDescending(i => i.BackupCreatedAt ?? DateTimeOffset.MinValue).First();
            foreach (var older in group.Where(i => !ReferenceEquals(i, newest)))
                older.SetResult(RestoreStatus.Skipped, $"Aynı sheet için daha yeni bir yedek kullanılıyor: {newest.BackupFile}");
        }
    }
}

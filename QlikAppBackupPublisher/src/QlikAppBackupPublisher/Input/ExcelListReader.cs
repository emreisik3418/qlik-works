using ClosedXML.Excel;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Models;
using QlikAppBackupPublisher.Qlik;
using Serilog;

namespace QlikAppBackupPublisher.Input;

/// <summary>
/// Excel listesini okur: kullanıcı + AppId. Boş satırlar atlanır; geçersiz GUID / kullanıcı ve tekrar eden AppId'ler
/// rapora Error/Skipped olarak düşer.
/// </summary>
public sealed class ExcelListReader(ExcelJobSettings settings)
{
    private readonly ILogger _log = Log.ForContext<ExcelListReader>();

    public List<WorkItem> Read(string path)
    {
        // Dosya Excel'de açıkken de okunabilsin
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var workbook = new XLWorkbook(stream);
        var worksheet = GetWorksheet(workbook, settings.SheetName);
        var (headerRow, userCol, appCol) = FindHeader(worksheet);

        var items = new List<WorkItem>();
        var seen = new Dictionary<Guid, int>();
        var lastRow = worksheet.LastRowUsed()?.RowNumber() ?? headerRow;
        var empty = 0;

        for (var r = headerRow + 1; r <= lastRow; r++)
        {
            var user = CellText(worksheet.Cell(r, userCol));
            var appRaw = CellText(worksheet.Cell(r, appCol));
            if (user.Length == 0 && appRaw.Length == 0) { empty++; continue; }

            var item = new WorkItem { SourceRow = r, InputUser = user, AppIdRaw = appRaw };
            items.Add(item);
            Validate(item, settings.EffectiveUserDirectories, seen);
        }

        _log.Information("Excel okundu: {Path} [{Sheet}] başlık satırı {Header}: {Total} satır ({Open} geçerli), {Empty} boş satır atlandı",
            path, worksheet.Name, headerRow, items.Count, items.Count(i => i.IsOpen), empty);
        return items;
    }

    /// <summary>Satır doğrulama (saf, test edilebilir).</summary>
    internal static void Validate(WorkItem item, IReadOnlyList<string> directories, Dictionary<Guid, int> seen)
    {
        if (item.AppIdRaw.Length == 0) { item.SetResult(ItemStatus.Error, "AppId boş"); return; }
        if (!TryParseGuid(item.AppIdRaw, out var appId)) { item.SetResult(ItemStatus.Error, $"Geçersiz AppId: '{item.AppIdRaw}'"); return; }
        item.AppId = appId;

        if (!QlikIdentity.TryParseUser(item.InputUser, directories, out var owner, out var error))
        {
            item.SetResult(ItemStatus.Error, error);
            return;
        }
        item.ExpectedOwner = owner;

        if (seen.TryGetValue(appId, out var first))
        {
            item.SetResult(ItemStatus.Skipped, $"Tekrar eden AppId (ilk geçtiği satır: {first})");
            return;
        }
        seen[appId] = item.SourceRow;
    }

    private static IXLWorksheet GetWorksheet(XLWorkbook workbook, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return workbook.Worksheet(1);
        var match = workbook.Worksheets.FirstOrDefault(w => string.Equals(w.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new InvalidOperationException(
            $"Excel'de '{name}' sayfası yok. Mevcut sayfalar: {string.Join(", ", workbook.Worksheets.Select(w => w.Name))}");
    }

    private (int HeaderRow, int UserColumn, int AppColumn) FindHeader(IXLWorksheet worksheet)
    {
        var maxRow = Math.Min(settings.HeaderSearchRows, worksheet.LastRowUsed()?.RowNumber() ?? 0);
        for (var r = 1; r <= maxRow; r++)
        {
            int? userCol = null, appCol = null;
            foreach (var cell in worksheet.Row(r).CellsUsed())
            {
                var text = CellText(cell);
                if (userCol is null && string.Equals(text, settings.UserColumn.Trim(), StringComparison.OrdinalIgnoreCase))
                    userCol = cell.Address.ColumnNumber;
                else if (appCol is null && string.Equals(text, settings.AppIdColumn.Trim(), StringComparison.OrdinalIgnoreCase))
                    appCol = cell.Address.ColumnNumber;
            }
            if (userCol is not null && appCol is not null) return (r, userCol.Value, appCol.Value);
        }

        throw new InvalidOperationException(
            $"'{worksheet.Name}' sayfasının ilk {settings.HeaderSearchRows} satırında '{settings.UserColumn}' ve '{settings.AppIdColumn}' başlıkları bulunamadı.");
    }

    private static string CellText(IXLCell cell)
    {
        var text = cell.Value.IsBlank ? "" : cell.GetFormattedString();
        return text.Replace(' ', ' ').Replace("​", "").Trim();
    }

    internal static bool TryParseGuid(string text, out Guid value)
    {
        var t = text.Trim().Trim('{', '}');
        return Guid.TryParseExact(t, "D", out value) || Guid.TryParseExact(t, "N", out value);
    }
}

using ClosedXML.Excel;
using QlikDescriptionUpdater.Models;
using QlikDescriptionUpdater.Processing;
using Serilog;

namespace QlikDescriptionUpdater.Reporting;

/// <summary>Her çalıştırmanın sonucunu yeni bir Excel dosyasına yazar.</summary>
public sealed class ReportWriter : IReportWriter
{
    public static readonly string[] Columns =
    [
        "SourceRow", "AppId", "AppName", "Stream", "AppPublished", "AppOwner",
        "Status", "Reason", "NewDescription", "OldDescription", "ProcessedAt"
    ];

    private readonly ILogger _log = Log.ForContext<ReportWriter>();

    public void Write(string outputPath, IReadOnlyList<DescriptionRow> rows, string modeText, string sourceText)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

        using var workbook = new XLWorkbook();
        var ws = workbook.AddWorksheet("Results");

        for (var c = 0; c < Columns.Length; c++)
        {
            var cell = ws.Cell(1, c + 1);
            cell.Value = Columns[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.LightGray;
        }

        var r = 2;
        foreach (var row in rows.OrderBy(x => x.RowNumber))
        {
            ws.Cell(r, 1).Value = row.RowNumber;
            ws.Cell(r, 2).Value = row.AppId == Guid.Empty ? row.AppIdRaw : row.AppId.ToString("D");
            ws.Cell(r, 3).Value = row.AppName ?? "";
            ws.Cell(r, 4).Value = row.StreamName ?? "";
            if (row.AppPublished is { } p) ws.Cell(r, 5).Value = p;
            ws.Cell(r, 6).Value = row.AppOwner ?? "";
            var status = ws.Cell(r, 7);
            status.Value = row.Status == RowStatus.Pending ? "" : row.Status.ToString();
            ws.Cell(r, 8).Value = row.Reason;
            ws.Cell(r, 9).Value = row.NewDescription;
            ws.Cell(r, 10).Value = row.OldDescription ?? "";
            if (row.ProcessedAt is { } at)
            {
                ws.Cell(r, 11).Value = at.LocalDateTime;
                ws.Cell(r, 11).Style.DateFormat.Format = "yyyy-MM-dd HH:mm:ss";
            }

            status.Style.Fill.BackgroundColor = row.Status switch
            {
                RowStatus.Updated => XLColor.LightGreen,
                RowStatus.WouldUpdate => XLColor.LightYellow,
                RowStatus.Unchanged => XLColor.WhiteSmoke,
                RowStatus.Skipped => XLColor.LightBlue,
                RowStatus.Error => XLColor.Salmon,
                _ => XLColor.NoColor
            };
            r++;
        }

        ws.SheetView.FreezeRows(1);
        ws.Range(1, 1, Math.Max(1, r - 1), Columns.Length).SetAutoFilter();
        foreach (var c in new[] { 1, 2, 3, 4, 5, 6, 7, 11 }) ws.Column(c).AdjustToContents(1, Math.Min(r, 500));
        ws.Column(8).Width = 50;
        ws.Column(9).Width = 60;
        ws.Column(10).Width = 60;
        ws.Columns(9, 10).Style.Alignment.WrapText = true;

        WriteSummarySheet(workbook, rows, modeText, sourceText);
        workbook.SaveAs(outputPath);
        _log.Information("Rapor yazıldı: {Output}", outputPath);
    }

    private static void WriteSummarySheet(XLWorkbook workbook, IReadOnlyList<DescriptionRow> rows, string modeText, string sourceText)
    {
        var ws = workbook.AddWorksheet("UpdateSummary");
        ws.Cell(1, 1).Value = "Mod";
        ws.Cell(1, 2).Value = modeText;
        ws.Cell(2, 1).Value = "Kaynak";
        ws.Cell(2, 2).Value = sourceText;
        ws.Cell(3, 1).Value = "Oluşturulma";
        ws.Cell(3, 2).Value = DateTime.Now;
        ws.Cell(3, 2).Style.DateFormat.Format = "yyyy-MM-dd HH:mm:ss";

        ws.Cell(5, 1).Value = "Status";
        ws.Cell(5, 2).Value = "Adet";
        ws.Row(5).Style.Font.Bold = true;

        var r = 6;
        foreach (var s in new[] { RowStatus.WouldUpdate, RowStatus.Updated, RowStatus.Unchanged, RowStatus.Skipped, RowStatus.Error })
        {
            ws.Cell(r, 1).Value = s.ToString();
            ws.Cell(r, 2).Value = rows.Count(x => x.Status == s);
            r++;
        }
        ws.Cell(r, 1).Value = "Toplam";
        ws.Cell(r, 2).Value = rows.Count;
        ws.Row(r).Style.Font.Bold = true;
        ws.Columns().AdjustToContents();
    }
}

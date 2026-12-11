using ClosedXML.Excel;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Models;

namespace QlikAppBackupPublisher.Reporting;

public sealed class RunSummary
{
    public JobKind Job { get; init; }
    public string Mode { get; init; } = "";
    public string Source { get; init; } = "";
    public string ExportNode { get; init; } = "";
    public string PublishNode { get; init; } = "";
    public string TargetStream { get; init; } = "";
    public PublishMode PublishMode { get; init; }
    public OwnerMode OwnerMode { get; init; }
    public ExistingTargetMode WhenTargetExists { get; init; }
    public DateTime StartedAt { get; init; }
    public DateTime? FinishedAt { get; set; }
    public string LedgerFile { get; init; } = "";
    public string BackupFolder { get; init; } = "";
    public string? Note { get; set; }
}

public interface IReportWriter
{
    void Write(string path, IReadOnlyList<WorkItem> items, RunSummary summary);
}

/// <summary>Results + Summary sayfalı Excel raporu.</summary>
public sealed class ReportWriter : IReportWriter
{
    private static readonly string[] Headers =
    [
        "SourceRow", "InputUser", "AppId", "AppName", "AppOwner", "SourceStream", "AppPublished",
        "Status", "Action", "Reason", "Warnings", "TargetName", "ExistingTargetAppId", "ResultAppId",
        "BackupFile", "BackupSizeMB", "ProcessedAt"
    ];

    public void Write(string path, IReadOnlyList<WorkItem> items, RunSummary summary)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var wb = new XLWorkbook();

        var ws = wb.AddWorksheet("Results");
        for (var c = 0; c < Headers.Length; c++) ws.Cell(1, c + 1).Value = Headers[c];
        ws.Row(1).Style.Font.Bold = true;

        var r = 2;
        foreach (var i in items)
        {
            var c = 1;
            ws.Cell(r, c++).Value = i.SourceRow;
            ws.Cell(r, c++).Value = i.InputUser;
            ws.Cell(r, c++).Value = i.AppId?.ToString("D") ?? i.AppIdRaw;
            ws.Cell(r, c++).Value = i.App?.Name ?? "";
            ws.Cell(r, c++).Value = i.App?.Owner?.ToString() ?? "";
            ws.Cell(r, c++).Value = i.App?.Stream?.Name ?? "";
            ws.Cell(r, c++).Value = i.App is null ? "" : i.App.Published ? "Evet" : "Hayır";
            ws.Cell(r, c++).Value = i.Status.ToString();
            ws.Cell(r, c++).Value = i.Action == PlannedAction.None ? "" : i.Action.ToString();
            ws.Cell(r, c++).Value = i.Reason;
            ws.Cell(r, c++).Value = string.Join(" | ", i.Warnings);
            ws.Cell(r, c++).Value = i.TargetName ?? "";
            ws.Cell(r, c++).Value = i.ExistingTarget?.Id.ToString("D") ?? "";
            ws.Cell(r, c++).Value = i.ResultAppId?.ToString("D") ?? "";
            ws.Cell(r, c++).Value = i.BackupFile ?? "";
            ws.Cell(r, c++).Value = i.BackupSize > 0 ? Math.Round(i.BackupSize / 1024d / 1024d, 2) : "";
            ws.Cell(r, c++).Value = i.ProcessedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "";

            var color = i.Status switch
            {
                ItemStatus.Error => "#F8D7DA",
                ItemStatus.Done => "#D4EDDA",
                ItemStatus.Planned => "#FFF3CD",
                _ => null
            };
            if (color is not null) ws.Range(r, 1, r, Headers.Length).Style.Fill.BackgroundColor = XLColor.FromHtml(color);
            r++;
        }
        if (items.Count > 0) ws.Range(1, 1, r - 1, Headers.Length).SetAutoFilter();
        ws.SheetView.FreezeRows(1);
        ws.Columns().AdjustToContents(1, Math.Min(r, 500), 8, 80);

        var s = wb.AddWorksheet("Summary");
        var rows = new (string Key, object Value)[]
        {
            ("Job", summary.Job.ToString()),
            ("Mode", summary.Mode),
            ("Source", summary.Source),
            ("ExportNode (Work)", summary.ExportNode),
            ("PublishNode (Stream)", summary.PublishNode),
            ("TargetStream", summary.TargetStream),
            ("PublishMode", summary.PublishMode.ToString()),
            ("OwnerMode", summary.OwnerMode.ToString()),
            ("WhenTargetExists", summary.WhenTargetExists.ToString()),
            ("StartedAt", summary.StartedAt.ToString("yyyy-MM-dd HH:mm:ss")),
            ("FinishedAt", summary.FinishedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? ""),
            ("Total", items.Count),
            ("Planned", items.Count(i => i.Status == ItemStatus.Planned)),
            ("Done", items.Count(i => i.Status == ItemStatus.Done)),
            ("Skipped", items.Count(i => i.Status == ItemStatus.Skipped)),
            ("Error", items.Count(i => i.Status == ItemStatus.Error)),
            ("BackupFolder", summary.BackupFolder),
            ("StateFile", summary.LedgerFile),
            ("Note", summary.Note ?? "")
        };
        for (var k = 0; k < rows.Length; k++)
        {
            s.Cell(k + 1, 1).Value = rows[k].Key;
            s.Cell(k + 1, 1).Style.Font.Bold = true;
            s.Cell(k + 1, 2).Value = rows[k].Value switch
            {
                int n => n,
                _ => rows[k].Value.ToString() ?? ""
            };
        }
        s.Columns().AdjustToContents();

        var temp = path + ".tmp.xlsx";
        wb.SaveAs(temp);
        File.Move(temp, path, overwrite: true);
    }
}

using System.Text.Json.Nodes;
using ClosedXML.Excel;
using QlikSheetCleaner.Configuration;
using QlikSheetCleaner.Restore;
using Xunit;

namespace QlikSheetCleaner.Tests;

public sealed class RestoreInputReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "qsc-restore-" + Guid.NewGuid().ToString("N"));
    private const string AppId = "a2a2a2a2-0000-0000-0000-000000000002";
    private const string SheetA = "22222222-0000-0000-0000-000000000003";
    private const string SheetB = "22222222-0000-0000-0000-000000000004";

    public RestoreInputReaderTests() => Directory.CreateDirectory(_dir);

    private string WriteBackup(string name, string sheetId, string createdAt, bool published = false, string qType = "sheet")
    {
        var json = new JsonObject
        {
            ["backupFormatVersion"] = 1,
            ["createdAt"] = createdAt,
            ["appId"] = AppId,
            ["appName"] = "Pub App",
            ["engineObjectId"] = sheetId,
            ["qrsObjectId"] = Guid.NewGuid().ToString(),
            ["title"] = "Sheet " + sheetId[^2..],
            ["owner"] = new JsonObject { ["userDirectory"] = "CORP", ["userId"] = "user2" },
            ["published"] = published,
            ["approved"] = false,
            ["propertyTree"] = new JsonObject
            {
                ["qProperty"] = new JsonObject { ["qInfo"] = new JsonObject { ["qId"] = sheetId, ["qType"] = qType } },
                ["qChildren"] = new JsonArray()
            }
        };
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json.ToJsonString());
        return path;
    }

    private static RestoreInputReader Reader() => new(new ExcelSettings());

    [Fact]
    public void Single_json_file_is_parsed()
    {
        var file = WriteBackup("x.json", SheetB, "2026-11-01T10:00:00+03:00", published: true);
        var item = Assert.Single(Reader().Read(file));
        Assert.True(item.IsReady);
        Assert.Equal(Guid.Parse(AppId), item.AppId);
        Assert.Equal(SheetB, item.EngineObjectId);
        Assert.True(item.WasPublished);
        Assert.Equal("CORP\\user2", item.Owner!.ToString());
    }

    [Fact]
    public void Folder_picks_newest_backup_and_ignores_non_backup_json()
    {
        WriteBackup(Path.Combine(AppId, SheetA + ".20261101100000.json"), SheetA, "2026-11-01T10:00:00+03:00");
        var newest = WriteBackup(Path.Combine(AppId, SheetA + ".json"), SheetA, "2026-11-05T10:00:00+03:00");
        File.WriteAllText(Path.Combine(_dir, "other.json"), "{\"foo\":1}");

        var items = Reader().Read(_dir);

        Assert.Equal(2, items.Count);
        Assert.Equal(newest, Assert.Single(items, i => i.IsReady).BackupFile);
        Assert.Contains("daha yeni", Assert.Single(items, i => !i.IsReady).Reason);
    }

    [Fact]
    public void Backup_with_wrong_type_is_error()
    {
        var file = WriteBackup("bad.json", SheetA, "2026-11-01T10:00:00+03:00", qType: "masterobject");
        var item = Assert.Single(Reader().Read(file));
        Assert.Equal(RestoreStatus.Error, item.Status);
    }

    [Fact]
    public void Report_takes_only_deleted_rows_and_skips_qvf()
    {
        var json = WriteBackup("b.json", SheetA, "2026-11-01T10:00:00+03:00");
        var report = Path.Combine(_dir, "report.xlsx");
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Sheet1");
            string[] header = ["AppId", "SheetId", "Scenario", "Status", "Reason", "BackupPath"];
            for (var c = 0; c < header.Length; c++) ws.Cell(1, c + 1).Value = header[c];
            ws.Cell(2, 1).Value = AppId; ws.Cell(2, 2).Value = SheetA; ws.Cell(2, 4).Value = "Deleted"; ws.Cell(2, 6).Value = json;
            ws.Cell(3, 1).Value = AppId; ws.Cell(3, 2).Value = SheetB; ws.Cell(3, 4).Value = "Error";
            ws.Cell(4, 1).Value = AppId; ws.Cell(4, 2).Value = SheetB; ws.Cell(4, 4).Value = "Deleted"; ws.Cell(4, 6).Value = @"C:\b\app.qvf";
            wb.SaveAs(report);
        }

        var items = Reader().Read(report);

        Assert.Equal(2, items.Count);
        Assert.Single(items, i => i.IsReady && i.EngineObjectId == SheetA);
        Assert.Contains(".qvf", Assert.Single(items, i => i.Status == RestoreStatus.Skipped).Reason);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }
}

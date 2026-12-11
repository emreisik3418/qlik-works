using ClosedXML.Excel;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Input;
using QlikAppBackupPublisher.Models;

namespace QlikAppBackupPublisher.Tests;

public class ExcelReaderTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qabp-{Guid.NewGuid():N}.xlsx");

    public void Dispose()
    {
        try { File.Delete(_file); } catch { /* yoksay */ }
    }

    [Fact]
    public void Reads_header_anywhere_in_first_rows_and_skips_empty_lines()
    {
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("Liste");
            ws.Cell(1, 1).Value = "Yedeklenecek app'ler";
            ws.Cell(3, 2).Value = "user";      // büyük/küçük harf önemsiz
            ws.Cell(3, 3).Value = "APPID";
            ws.Cell(4, 2).Value = @"SIRKET\a1";
            ws.Cell(4, 3).Value = "11111111-2222-3333-4444-555555555555";
            // 5. satır boş
            ws.Cell(6, 2).Value = "b2";
            ws.Cell(6, 3).Value = "geçersiz";
            wb.SaveAs(_file);
        }

        var items = new ExcelListReader(new ExcelJobSettings { DefaultUserDirectory = "SIRKET" }).Read(_file);

        Assert.Equal(2, items.Count);
        Assert.Equal(4, items[0].SourceRow);
        Assert.True(items[0].IsOpen);
        Assert.Equal(6, items[1].SourceRow);
        Assert.Equal(ItemStatus.Error, items[1].Status);
    }

    [Fact]
    public void Missing_headers_throw()
    {
        using (var wb = new XLWorkbook())
        {
            wb.AddWorksheet("Liste").Cell(1, 1).Value = "Başka";
            wb.SaveAs(_file);
        }
        Assert.Throws<InvalidOperationException>(() => new ExcelListReader(new ExcelJobSettings()).Read(_file));
    }
}

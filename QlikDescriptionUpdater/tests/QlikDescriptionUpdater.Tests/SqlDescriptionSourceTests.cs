using System.Data;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Source;

namespace QlikDescriptionUpdater.Tests;

public class SqlDescriptionSourceTests
{
    [Fact]
    public async Task Reads_columns_case_insensitively_and_converts_values()
    {
        var table = new DataTable();
        table.Columns.Add("OTHER", typeof(int));
        table.Columns.Add("app_id", typeof(object));
        table.Columns.Add("Description", typeof(string));
        var g = Guid.NewGuid();
        table.Rows.Add(1, g, "Satış");
        table.Rows.Add(2, "  abc ", DBNull.Value);

        using var reader = table.CreateDataReader();
        var records = await SqlDescriptionSource.ReadRecordsAsync(reader, "APP_ID", "DESCRIPTION", CancellationToken.None);

        Assert.Equal(2, records.Count);
        Assert.Equal(1, records[0].RowNumber);
        Assert.Equal(g.ToString("D"), records[0].AppIdRaw);
        Assert.Equal("Satış", records[0].Description);
        Assert.Equal("", records[1].Description);
    }

    [Fact]
    public async Task Missing_column_throws_with_available_columns()
    {
        var table = new DataTable();
        table.Columns.Add("ID", typeof(string));
        using var reader = table.CreateDataReader();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SqlDescriptionSource.ReadRecordsAsync(reader, "APP_ID", "DESCRIPTION", CancellationToken.None));
        Assert.Contains("ID", ex.Message);
    }

    [Theory]
    [InlineData("SELECT 1 FROM dual;  ", DbProvider.Oracle, "SELECT 1 FROM dual")]
    [InlineData("SELECT 1;", DbProvider.SqlServer, "SELECT 1;")]
    public void PrepareQuery_trims_oracle_semicolon(string sql, DbProvider provider, string expected) =>
        Assert.Equal(expected, SqlDescriptionSource.PrepareQuery(sql, provider));
}

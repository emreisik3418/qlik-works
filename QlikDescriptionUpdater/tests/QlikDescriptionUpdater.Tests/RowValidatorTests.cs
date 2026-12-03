using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Models;
using QlikDescriptionUpdater.Processing;

namespace QlikDescriptionUpdater.Tests;

public class RowValidatorTests
{
    private const string A1 = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
    private const string A3 = "a5b2c7d8-1e2f-4a3b-9c8d-7e6f5a4b3c21";

    private static List<DescriptionRow> Validate(EmptyDescriptionMode empty = EmptyDescriptionMode.Skip, int maxLen = 0,
        params (string App, string? Desc)[] items) =>
        RowValidator.Validate(items.Select((x, i) => new SourceRecord(i + 1, x.App, x.Desc)),
            new ProcessingSettings { EmptyDescription = empty, MaxDescriptionLength = maxLen });

    [Fact]
    public void Valid_rows_are_normalized()
    {
        var rows = Validate(items: [(A1, "Satış\r\nraporu "), ($"{{{A3.ToUpperInvariant()}}}", "Stok")]);

        Assert.All(rows, r => Assert.True(r.IsValid));
        Assert.Equal("Satış\nraporu", rows[0].NewDescription);
        Assert.Equal(Guid.Parse(A3), rows[1].AppId);
    }

    [Fact]
    public void Invalid_guid_and_missing_app_are_errors()
    {
        var rows = Validate(items: [("abc", "x"), ("", "y")]);

        Assert.All(rows, r => Assert.Equal(RowStatus.Error, r.Status));
        Assert.Contains("Geçersiz GUID", rows[0].Reason);
        Assert.Contains("AppId boş", rows[1].Reason);
    }

    [Fact]
    public void Null_description_is_skipped_by_default_and_allowed_with_clear()
    {
        Assert.Equal(RowStatus.Skipped, Validate(items: [(A1, null)])[0].Status);

        var row = Validate(EmptyDescriptionMode.Clear, items: [(A1, null)])[0];
        Assert.True(row.IsValid);
        Assert.Equal("", row.NewDescription);
    }

    [Fact]
    public void Same_app_same_text_is_duplicate_skip()
    {
        var rows = Validate(items: [(A1, "x"), (A1, "x ")]);
        Assert.True(rows[0].IsValid);
        Assert.Equal(RowStatus.Skipped, rows[1].Status);
    }

    [Fact]
    public void Same_app_different_text_marks_both_as_error()
    {
        var rows = Validate(items: [(A1, "x"), (A3, "z"), (A1, "y")]);

        Assert.False(rows[0].IsValid);
        Assert.Equal(RowStatus.Error, rows[0].Status);
        Assert.Equal(RowStatus.Error, rows[2].Status);
        Assert.True(rows[1].IsValid);
    }

    [Fact]
    public void Too_long_description_is_error() =>
        Assert.Equal(RowStatus.Error, Validate(maxLen: 10, items: [(A1, new string('a', 11))])[0].Status);
}

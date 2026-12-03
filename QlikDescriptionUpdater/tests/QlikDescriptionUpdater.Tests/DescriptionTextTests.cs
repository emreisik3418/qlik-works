using System.Text.Json.Nodes;
using QlikDescriptionUpdater.Processing;
using QlikDescriptionUpdater.Qlik;

namespace QlikDescriptionUpdater.Tests;

public class DescriptionTextTests
{
    [Theory]
    [InlineData(null, "")]
    [InlineData("  Satış raporu  ", "Satış raporu")]
    [InlineData("a\r\nb", "a\nb")]
    [InlineData("a\rb", "a\nb")]
    [InlineData("x y​", "x y")]
    public void Normalize_cleans_whitespace_and_line_endings(string? input, string expected) =>
        Assert.Equal(expected, DescriptionText.Normalize(input));

    [Fact]
    public void AreEqual_ignores_line_ending_and_trailing_space_differences() =>
        Assert.True(DescriptionText.AreEqual("Günlük\r\nsatış ", "Günlük\nsatış"));

    [Fact]
    public void AreEqual_is_case_sensitive() =>
        Assert.False(DescriptionText.AreEqual("satış", "Satış"));

    [Fact]
    public void Preview_truncates_and_flattens() =>
        Assert.Equal("ab cd…", DescriptionText.Preview("ab\ncdef", 5));

    [Fact]
    public void ApplyDescription_changes_only_description()
    {
        var node = JsonNode.Parse("""{"id":"x","name":"App","description":"eski","modifiedDate":"2026-01-01T00:00:00.000Z","customProperties":[]}""")!.AsObject();
        QrsClient.ApplyDescription(node, "yeni");

        Assert.Equal("yeni", node["description"]!.GetValue<string>());
        Assert.Equal("App", node["name"]!.GetValue<string>());
        Assert.Equal("2026-01-01T00:00:00.000Z", node["modifiedDate"]!.GetValue<string>());
        Assert.NotNull(node["customProperties"]);
    }
}

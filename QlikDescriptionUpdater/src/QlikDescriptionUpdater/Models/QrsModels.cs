using System.Text.Json.Serialization;

namespace QlikDescriptionUpdater.Models;

public sealed class QrsUser
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("userId")] public string UserId { get; set; } = "";
    [JsonPropertyName("userDirectory")] public string UserDirectory { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }

    public override string ToString() => $"{UserDirectory}\\{UserId}";
}

public sealed class QrsStream
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string? Name { get; set; }
}

public sealed class QrsApp
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("published")] public bool Published { get; set; }
    [JsonPropertyName("modifiedDate")] public DateTime ModifiedDate { get; set; }
    [JsonPropertyName("owner")] public QrsUser? Owner { get; set; }
    [JsonPropertyName("stream")] public QrsStream? Stream { get; set; }
}

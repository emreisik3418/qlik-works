using System.Text.Json.Serialization;

namespace QlikAppBackupPublisher.Models;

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
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class QrsApp
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("published")] public bool Published { get; set; }
    [JsonPropertyName("publishTime")] public DateTime? PublishTime { get; set; }
    [JsonPropertyName("modifiedDate")] public DateTime ModifiedDate { get; set; }
    [JsonPropertyName("fileSize")] public long FileSize { get; set; }
    [JsonPropertyName("owner")] public QrsUser? Owner { get; set; }
    [JsonPropertyName("stream")] public QrsStream? Stream { get; set; }
}

public sealed class QrsTag
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

/// <summary>/qrs/servernodeconfiguration/full</summary>
public sealed class QrsServerNode
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("hostName")] public string HostName { get; set; } = "";
    [JsonPropertyName("isCentral")] public bool IsCentral { get; set; }
    [JsonPropertyName("tags")] public List<QrsTag> Tags { get; set; } = [];

    public override string ToString() => $"{Name} ({HostName})";
}

public sealed class QrsExportTicket
{
    [JsonPropertyName("exportToken")] public Guid ExportToken { get; set; }
    [JsonPropertyName("appId")] public Guid AppId { get; set; }
    [JsonPropertyName("downloadPath")] public string? DownloadPath { get; set; }
}

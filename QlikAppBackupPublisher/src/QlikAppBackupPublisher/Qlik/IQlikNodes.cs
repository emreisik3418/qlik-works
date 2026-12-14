using QlikAppBackupPublisher.Models;

namespace QlikAppBackupPublisher.Qlik;

/// <summary>Export (Work) node'unda yapılan işlemler: app okuma ve datasız .qvf export.</summary>
public interface IExportNode
{
    string Host { get; }
    Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct);
    /// <summary>Kimlikte dizin yoksa yalnızca kullanıcı adına göre (tüm dizinler) döner.</summary>
    Task<IReadOnlyList<QrsApp>> GetAppsByOwnerAsync(QlikIdentity owner, CancellationToken ct);
    /// <summary>.qvf'i <paramref name="targetFile"/>'a indirir, boyutu döner.</summary>
    Task<long> ExportAppAsync(Guid appId, string targetFile, bool skipData, CancellationToken ct);
}

/// <summary>Publish (Stream) node'unda yapılan işlemler: stream, upload, owner, publish, replace.</summary>
public interface IPublishNode
{
    string Host { get; }
    Task<IReadOnlyList<QrsStream>> GetStreamsAsync(CancellationToken ct);
    /// <summary>GET /qrs/app/{id} bu node üzerinden; 404 ise null.</summary>
    Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct);
    Task<IReadOnlyList<QrsApp>> GetAppsInStreamAsync(Guid streamId, CancellationToken ct);
    Task<QrsApp> UploadAppAsync(string qvfFile, string name, CancellationToken ct);
    Task ChangeAppOwnerAsync(Guid appId, Guid ownerUserId, CancellationToken ct);
    Task<QrsApp> PublishAppAsync(Guid appId, Guid streamId, string name, CancellationToken ct);
    /// <summary>Hedef app'in içeriğini kaynak app ile değiştirir (QRS replace). Hedefin id/sahip/stream'i korunur.</summary>
    Task ReplaceAppAsync(Guid sourceAppId, Guid targetAppId, CancellationToken ct);
    Task DeleteAppAsync(Guid appId, CancellationToken ct);
}

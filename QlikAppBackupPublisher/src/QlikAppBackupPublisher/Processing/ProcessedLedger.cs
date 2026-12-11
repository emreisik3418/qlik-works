using System.Text.Json;

namespace QlikAppBackupPublisher.Processing;

public sealed class LedgerEntry
{
    public Guid SourceAppId { get; set; }
    public string SourceAppName { get; set; } = "";
    public string SourceOwner { get; set; } = "";
    public Guid TargetStreamId { get; set; }
    public string TargetStreamName { get; set; } = "";
    public Guid TargetAppId { get; set; }
    public string TargetAppName { get; set; } = "";
    public string Action { get; set; } = "";
    public string BackupFile { get; set; } = "";
    public DateTimeOffset ProcessedAt { get; set; }
}

/// <summary>
/// İşlenen app'lerin kaydı (state\processed-{iş}.json). Aynı app aynı hedef stream'e ikinci kez işlenmez;
/// periyodik çalıştırılan ayrılan kullanıcı işinde her seferinde aynı app'lerin yeniden yayınlanmasını önler.
/// Her başarılı işlemden sonra dosya atomik olarak yeniden yazılır.
/// </summary>
public sealed class ProcessedLedger
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private readonly string _path;
    private readonly Dictionary<(Guid App, Guid Stream), LedgerEntry> _entries = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ProcessedLedger(string path) => _path = path;

    public string FilePath => _path;
    public int Count => _entries.Count;

    public static ProcessedLedger Load(string path)
    {
        var ledger = new ProcessedLedger(path);
        if (File.Exists(path))
        {
            var list = JsonSerializer.Deserialize<List<LedgerEntry>>(File.ReadAllText(path)) ?? [];
            foreach (var e in list) ledger._entries[(e.SourceAppId, e.TargetStreamId)] = e;
        }
        return ledger;
    }

    public bool TryGet(Guid sourceAppId, Guid targetStreamId, out LedgerEntry entry) =>
        _entries.TryGetValue((sourceAppId, targetStreamId), out entry!);

    public async Task AddAsync(LedgerEntry entry, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _entries[(entry.SourceAppId, entry.TargetStreamId)] = entry;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
            var temp = _path + ".tmp";
            var data = _entries.Values.OrderBy(e => e.ProcessedAt).ToList();
            // İptal edilse bile yarım dosya kalmasın: yazma CancellationToken.None ile yapılır
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(data, Options), CancellationToken.None);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}

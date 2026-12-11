using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Models;
using QlikAppBackupPublisher.Qlik;
using Serilog;

namespace QlikAppBackupPublisher.Input;

/// <summary>İşlenecek app listesini üretir (app bilgileri Work node'undan okunur).</summary>
public interface IWorkItemSource
{
    string Describe();
    Task<List<WorkItem>> LoadAsync(IExportNode exportNode, CancellationToken ct);
}

/// <summary>Excel listesi: her satır bir kullanıcı + AppId. App sahibi listedeki kullanıcı ile karşılaştırılır.</summary>
public sealed class ExcelWorkItemSource(string path, ExcelJobSettings settings, Func<string, List<WorkItem>>? reader = null) : IWorkItemSource
{
    private readonly ILogger _log = Log.ForContext<ExcelWorkItemSource>();

    public string Describe() => $"Excel: {path}";

    public async Task<List<WorkItem>> LoadAsync(IExportNode exportNode, CancellationToken ct)
    {
        var items = (reader ?? new ExcelListReader(settings).Read)(path);

        foreach (var item in items.Where(i => i.IsOpen))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var app = await exportNode.GetAppAsync(item.AppId!.Value, ct);
                if (app is null)
                {
                    item.SetResult(ItemStatus.Error, "App bulunamadı");
                    continue;
                }
                item.App = app;
                CheckOwner(item, app, settings.RequireOwnerMatch, settings.EffectiveUserDirectories);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Error(ex, "App okunamadı: satır {Row}, {AppId}", item.SourceRow, item.AppId);
                item.SetResult(ItemStatus.Error, $"App okunamadı: {ex.Message}");
            }
        }
        return items;
    }

    internal static void CheckOwner(WorkItem item, QrsApp app, bool requireMatch, IReadOnlyList<string> directories)
    {
        if (item.ExpectedOwner is null) return;
        if (item.ExpectedOwner.MatchesOwner(app.Owner?.UserDirectory, app.Owner?.UserId, directories)) return;

        var allowed = item.ExpectedOwner.HasDirectory || directories.Count == 0 ? "" : $" (izinli dizinler: {string.Join(", ", directories)})";
        var message = $"App sahibi listedeki kullanıcı değil: listede {item.ExpectedOwner}{allowed}, Qlik'te {app.Owner?.ToString() ?? "(yok)"}";
        if (requireMatch) item.SetResult(ItemStatus.Error, message);
        else item.Warnings.Add(message);
    }
}

/// <summary>
/// İşten ayrılan kullanıcılar: sorgudan gelen her kullanıcının app'leri QRS'ten owner filtresiyle bulunur.
/// Varsayılan olarak yalnızca yayınlanmamış (Work) app'ler alınır.
/// </summary>
public sealed class LeaversWorkItemSource(
    Func<CancellationToken, Task<IReadOnlyList<LeaverRecord>>> readLeavers,
    string description,
    LeaversJobSettings settings) : IWorkItemSource
{
    private readonly ILogger _log = Log.ForContext<LeaversWorkItemSource>();

    public string Describe() => description;

    public async Task<List<WorkItem>> LoadAsync(IExportNode exportNode, CancellationToken ct)
    {
        var leavers = await readLeavers(ct);
        var items = new List<WorkItem>();
        var seenUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = settings.EffectiveUserDirectories;

        foreach (var leaver in leavers)
        {
            ct.ThrowIfCancellationRequested();
            if (leaver.UserId.Length == 0) continue; // boş satır
            var raw = string.IsNullOrEmpty(leaver.UserDirectory) || leaver.UserId.Contains('\\')
                ? leaver.UserId
                : $"{leaver.UserDirectory}\\{leaver.UserId}";
            if (!QlikIdentity.TryParseUser(raw, directories, out var user, out var error))
            {
                items.Add(Info(leaver.RowNumber, raw, ItemStatus.Error, error));
                continue;
            }
            if (!seenUsers.Add(user.ToString())) continue; // aynı kullanıcı sorguda birden fazla satırda

            IReadOnlyList<QrsApp> apps;
            try
            {
                apps = (await exportNode.GetAppsByOwnerAsync(user, ct))
                    .Where(a => user.MatchesOwner(a.Owner?.UserDirectory, a.Owner?.UserId, directories))
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.Error(ex, "Kullanıcının app'leri okunamadı: {User}", user);
                items.Add(Info(leaver.RowNumber, raw, ItemStatus.Error, $"App'ler okunamadı: {ex.Message}"));
                continue;
            }

            var selected = apps.Where(a => settings.IncludePublishedApps || !a.Published).OrderBy(a => a.Name).ToList();
            if (selected.Count == 0)
            {
                var reason = apps.Count == 0
                    ? "Kullanıcının app'i yok"
                    : $"Kullanıcının yayınlanmamış app'i yok ({apps.Count} yayınlanmış app atlandı; IncludePublishedApps=false)";
                items.Add(Info(leaver.RowNumber, raw, ItemStatus.Skipped, reason));
                continue;
            }

            foreach (var app in selected)
            {
                items.Add(new WorkItem
                {
                    SourceRow = leaver.RowNumber,
                    InputUser = raw,
                    AppIdRaw = app.Id.ToString("D"),
                    AppId = app.Id,
                    App = app,
                    ExpectedOwner = user
                });
            }
            _log.Information("{User}: {Selected} app işlenecek ({Total} app'ten)", user, selected.Count, apps.Count);
        }

        _log.Information("Ayrılan kullanıcılar: {Users} kullanıcı, {Apps} app", seenUsers.Count, items.Count(i => i.App is not null));
        return items;
    }

    private static WorkItem Info(int row, string user, ItemStatus status, string reason)
    {
        var item = new WorkItem { SourceRow = row, InputUser = user };
        item.SetResult(status, reason);
        return item;
    }
}

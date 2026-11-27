using System.Text.Json.Nodes;
using QlikSheetCleaner.Models;
using QlikSheetCleaner.Qlik;
using Serilog;

namespace QlikSheetCleaner.Restore;

/// <summary>
/// JSON yedeklerden sheet geri yükleme (yalnızca yayınlanmış app'ler; Senaryo B/C yedekleri).
/// Engine: owner adına CreateObject + SetFullPropertyTree (DoSave YOK — yayınlanmış app).
/// Owner adına bağlanılamazsa (403) servis hesabıyla oluşturulur, ardından QRS ile sahibi gerçek owner'a çevrilir.
/// Community sheet'ler (published=true) QRS ile yeniden publish edilir.
/// </summary>
public sealed class RestoreService
{
    private readonly QrsClient _qrs;
    private readonly EngineClient _engine;
    private readonly bool _fallbackToServiceAccount;
    private readonly TimeSpan _syncTimeout;
    private readonly ILogger _log = Log.ForContext<RestoreService>();

    public RestoreService(QrsClient qrs, EngineClient engine, bool fallbackToServiceAccount, TimeSpan syncTimeout)
    {
        _qrs = qrs;
        _engine = engine;
        _fallbackToServiceAccount = fallbackToServiceAccount;
        _syncTimeout = syncTimeout;
    }

    // ---------------------------------------------------------------- ön kontrol (QRS, salt okuma)

    public async Task PreflightAppAsync(Guid appId, IReadOnlyList<RestoreItem> items, bool execute, CancellationToken ct)
    {
        QrsApp? app;
        try
        {
            app = await _qrs.GetAppAsync(appId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var i in items) i.SetResult(RestoreStatus.Error, $"App bilgisi okunamadı: {ex.Message}");
            return;
        }

        if (app is null)
        {
            foreach (var i in items) i.SetResult(RestoreStatus.Error, "App bulunamadı (QRS 404)");
            return;
        }
        if (!app.Published)
        {
            foreach (var i in items)
                i.SetResult(RestoreStatus.Error, "App yayınlanmamış; JSON geri yükleme yalnızca yayınlanmış app'ler için (Work app → .qvf)");
            return;
        }

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            item.AppName = app.Name;
            try
            {
                var existing = await _qrs.FindObjectsByEngineIdAsync(appId, item.EngineObjectId, ct);
                if (existing.Count > 0)
                {
                    var e = existing[0];
                    item.SetResult(RestoreStatus.Skipped, $"Sheet zaten mevcut (owner {e.Owner}, objectType={e.ObjectType}); dokunulmadı");
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                item.SetResult(RestoreStatus.Error, $"Ön kontrol başarısız: {ex.Message}");
                continue;
            }

            item.SetResult(RestoreStatus.WouldRestore, execute
                ? "Geri yüklenmeye hazır"
                : $"Dry-run: geri yüklenecekti{(item.WasPublished ? " (+ publish)" : "")}");
        }
    }

    // ---------------------------------------------------------------- geri yükleme

    public async Task RestoreAppAsync(Guid appId, IReadOnlyList<RestoreItem> items, CancellationToken ct)
    {
        // 1) Engine: owner başına bir oturum (veriyle açılır; noData oturumda nesne oluşturulmaz)
        var created = new List<RestoreItem>();
        EngineSession? serviceSession = null;
        Exception? serviceError = null;
        var serviceTried = false;

        try
        {
            foreach (var group in items.GroupBy(i => i.Owner!, OwnerComparer.Instance))
            {
                if (ct.IsCancellationRequested) break;
                var owner = group.Key;

                EngineSession? ownerSession = null;
                Exception? ownerError = null;
                try
                {
                    ownerSession = await _engine.OpenAppAsync(appId, owner, noData: false, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ownerError = ex;
                    _log.Warning("Geri yükleme için app {AppId} owner {Owner} adına açılamadı: {Error}", appId, owner, ex.Message);
                }

                var session = ownerSession;
                string? ownerNote = null;
                if (session is null)
                {
                    ownerNote = $"owner ({owner}) adına bağlanılamadı: {ownerError!.Message}";
                    var canFallback = _fallbackToServiceAccount && !owner.Matches(_engine.ServiceAccount) &&
                                      ownerError is EngineException or UnauthorizedAccessException or InvalidOperationException;
                    if (!canFallback)
                    {
                        foreach (var i in group) i.SetResult(RestoreStatus.Error, $"Geri yüklenemedi: {ownerNote}");
                        continue;
                    }

                    if (!serviceTried)
                    {
                        serviceTried = true;
                        try
                        {
                            serviceSession = await _engine.OpenAppAsync(appId, _engine.ServiceAccount, noData: false, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            serviceError = ex;
                        }
                    }
                    if (serviceSession is null)
                    {
                        foreach (var i in group)
                            i.SetResult(RestoreStatus.Error, $"Geri yüklenemedi: {ownerNote}; servis hesabıyla da bağlanılamadı: {serviceError?.Message}");
                        continue;
                    }
                    session = serviceSession;
                }

                try
                {
                    foreach (var item in group)
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            var tree = item.PropertyTree!;
                            var handle = await session.CreateObjectAsync(tree["qProperty"]!, ct);
                            await session.SetFullPropertyTreeAsync(handle, tree, ct);
                            item.CreatedAs = session.Identity;
                            created.Add(item);
                            _log.Information("Engine'de oluşturuldu ({User}): {Item}", session.Identity, item);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            _log.Error(ex, "Sheet oluşturulamadı: {Item}", item);
                            item.SetResult(RestoreStatus.Error, ownerNote is null
                                ? $"Engine'de oluşturulamadı: {ex.Message}"
                                : $"Geri yüklenemedi: {ownerNote}; servis hesabıyla: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    if (ownerSession is not null) await ownerSession.DisposeAsync();
                }
            }
        }
        finally
        {
            if (serviceSession is not null) await serviceSession.DisposeAsync();
        }

        // 2) QRS: nesnenin repository'ye yansımasını bekle, gerekirse sahibini düzelt ve publish et.
        //    İptal edilmiş olsa bile Engine'de oluşturulanların son adımları tamamlanır.
        foreach (var item in created)
        {
            try
            {
                await FinalizeAsync(appId, item);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Geri yükleme son adımı başarısız: {Item}", item);
                item.SetResult(RestoreStatus.Error,
                    $"Sheet Engine'de oluşturuldu ({item.CreatedAs}) ama son adım başarısız: {ex.Message}. QMC'den kontrol edin.");
            }
        }
    }

    private async Task FinalizeAsync(Guid appId, RestoreItem item)
    {
        using var timeout = new CancellationTokenSource(_syncTimeout + TimeSpan.FromSeconds(30));
        var ct = timeout.Token;

        var qrsObject = await WaitForQrsObjectAsync(appId, item.EngineObjectId, ct);
        if (qrsObject is null)
        {
            item.SetResult(RestoreStatus.Error,
                $"Engine'de oluşturuldu ({item.CreatedAs}) ama {_syncTimeout.TotalSeconds:n0} sn içinde QRS'te görünmedi; birkaç dakika sonra QMC'den kontrol edin");
            return;
        }

        var notes = new List<string>();

        // Servis hesabıyla oluşturulduysa sahibi gerçek owner'a çevir
        var currentOwner = qrsObject.Owner is null ? null : new QlikIdentity(qrsObject.Owner.UserDirectory, qrsObject.Owner.UserId);
        if (currentOwner is null || !currentOwner.Matches(item.Owner!))
        {
            var user = await _qrs.FindUserAsync(item.Owner!.UserDirectory, item.Owner.UserId, ct);
            if (user is null)
            {
                notes.Add($"UYARI: owner {item.Owner} QRS'te bulunamadı, sahibi {currentOwner} olarak kaldı");
            }
            else
            {
                await _qrs.ChangeAppObjectOwnerAsync(qrsObject.Id, user.Id, ct);
                notes.Add($"sahibi {currentOwner} → {item.Owner} olarak düzeltildi");
            }
        }

        if (item.WasPublished && !qrsObject.Published)
        {
            await _qrs.PublishAppObjectAsync(qrsObject.Id, ct);
            notes.Add("community sheet olarak yeniden publish edildi");
        }

        var via = item.CreatedAs is { } who && !who.Matches(item.Owner!) ? $" (servis hesabıyla: {who})" : "";
        item.SetResult(RestoreStatus.Restored,
            $"Geri yüklendi{via}" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : ""));
    }

    private async Task<QrsAppObject?> WaitForQrsObjectAsync(Guid appId, string engineObjectId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + _syncTimeout;
        while (true)
        {
            var found = await _qrs.FindObjectsByEngineIdAsync(appId, engineObjectId, ct);
            var sheet = found.FirstOrDefault(o => string.Equals(o.ObjectType, "sheet", StringComparison.OrdinalIgnoreCase));
            if (sheet is not null) return sheet;
            if (DateTime.UtcNow >= deadline) return null;
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    private sealed class OwnerComparer : IEqualityComparer<QlikIdentity>
    {
        public static readonly OwnerComparer Instance = new();
        public bool Equals(QlikIdentity? x, QlikIdentity? y) => x is not null && y is not null && x.Matches(y);
        public int GetHashCode(QlikIdentity obj) =>
            HashCode.Combine(obj.UserDirectory.ToUpperInvariant(), obj.UserId.ToUpperInvariant());
    }
}

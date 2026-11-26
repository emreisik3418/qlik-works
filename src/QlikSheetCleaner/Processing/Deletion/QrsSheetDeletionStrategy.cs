using QlikSheetCleaner.Models;
using QlikSheetCleaner.Qlik;
using Serilog;

namespace QlikSheetCleaner.Processing.Deletion;

/// <summary>
/// Senaryo B (kişisel) ve C (community, izin verildiyse) — yayınlanmış app'ler:
/// owner adına Engine'den JSON yedek → (C: unpublish) → approved=false tekrar kontrolü → DELETE /qrs/app/object/{id}.
/// Bu app'lerde DoSave ÇAĞRILMAZ ve app Engine üzerinden DEĞİŞTİRİLMEZ (Engine oturumu yalnızca okuma için açılır).
/// </summary>
public sealed class QrsSheetDeletionStrategy : ISheetDeletionStrategy
{
    private readonly QrsClient _qrs;
    private readonly EngineClient _engine;
    private readonly BackupService _backup;
    private readonly bool _backupWithoutData;
    private readonly bool _fallbackToServiceAccount;
    private readonly ILogger _log = Log.ForContext<QrsSheetDeletionStrategy>();

    public QrsSheetDeletionStrategy(QrsClient qrs, EngineClient engine, BackupService backup, bool backupWithoutData,
        bool fallbackToServiceAccount = true)
    {
        _qrs = qrs;
        _engine = engine;
        _backup = backup;
        _backupWithoutData = backupWithoutData;
        _fallbackToServiceAccount = fallbackToServiceAccount;
    }

    public string Name => "QRS (Senaryo B/C)";

    public bool CanHandle(DeleteAction action) =>
        action is DeleteAction.QrsDelete or DeleteAction.QrsUnpublishThenDelete;

    public async Task ExecuteAsync(QrsApp app, IReadOnlyList<SheetRow> rows, CancellationToken ct)
    {
        if (!app.Published)
        {
            foreach (var r in rows) r.SetResult(RowStatus.Error, "QRS silme stratejisi yayınlanmamış app için çağrıldı; işlem yapılmadı");
            return;
        }

        // 1) Yedek: her owner için tek Engine oturumu (salt okuma).
        //    Owner adına app açılamazsa (ör. 403 - kullanıcı pasif / stream erişimi yok) ve izin verildiyse
        //    servis hesabıyla açılan TEK bir oturumla denenir. Servis hesabı kişisel sheet'i göremezse satır Error kalır.
        var backedUp = new List<SheetRow>();
        EngineSession? serviceSession = null;
        Exception? serviceOpenError = null;
        var serviceTried = false;

        try
        {
            foreach (var group in rows.GroupBy(r => r.Owner!, OwnerComparer.Instance))
            {
                if (ct.IsCancellationRequested) return;
                var owner = group.Key;

                EngineSession? ownerSession = null;
                Exception? ownerError = null;
                try
                {
                    ownerSession = await _engine.OpenAppAsync(app.Id, owner, _backupWithoutData, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    ownerError = ex;
                    _log.Warning("Yedek için app {AppId} owner {Owner} adına açılamadı: {Error}", app.Id, owner, ex.Message);
                }

                var session = ownerSession;
                string? ownerFailureNote = null;

                if (session is null)
                {
                    ownerFailureNote = $"owner ({owner}) adına bağlanılamadı: {ownerError!.Message}";

                    if (!CanFallBackToServiceAccount(owner, ownerError))
                    {
                        foreach (var r in group)
                            r.SetResult(RowStatus.Error, $"Yedek alınamadı: app'e {ownerFailureNote}");
                        continue;
                    }

                    if (!serviceTried)
                    {
                        serviceTried = true;
                        try
                        {
                            _log.Information("App {AppId}: yedek servis hesabı ({Service}) ile denenecek", app.Id, _engine.ServiceAccount);
                            serviceSession = await _engine.OpenAppAsync(app.Id, _engine.ServiceAccount, _backupWithoutData, ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            serviceOpenError = ex;
                            _log.Error(ex, "App {AppId} servis hesabıyla da açılamadı", app.Id);
                        }
                    }

                    if (serviceSession is null)
                    {
                        foreach (var r in group)
                            r.SetResult(RowStatus.Error,
                                $"Yedek alınamadı: {ownerFailureNote}; servis hesabı ({_engine.ServiceAccount}) ile de bağlanılamadı: {serviceOpenError?.Message}");
                        continue;
                    }

                    session = serviceSession;
                }

                try
                {
                    foreach (var row in group)
                    {
                        if (ct.IsCancellationRequested) break;
                        try
                        {
                            row.BackupPath = await _backup.BackupSheetAsync(session, app, row, ct);
                            row.BackupTakenAs = session.Identity;
                            backedUp.Add(row);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            _log.Error(ex, "Sheet yedeği alınamadı ({User}): {Row}", session.Identity, row);
                            row.SetResult(RowStatus.Error, ownerFailureNote is null
                                ? $"Yedek alınamadı (JSON): {ex.Message}"
                                : $"Yedek alınamadı: {ownerFailureNote}; servis hesabı ({session.Identity}) ile: {ex.Message}");
                        }
                    }
                }
                finally
                {
                    // Owner oturumu silmeden ÖNCE kapatılır; servis oturumu app sonunda kapanır.
                    if (ownerSession is not null) await ownerSession.DisposeAsync();
                }
            }
        }
        finally
        {
            if (serviceSession is not null) await serviceSession.DisposeAsync();
        }

        // 2) Silme (retry yok)
        foreach (var row in backedUp)
        {
            if (ct.IsCancellationRequested) return;
            try
            {
                await DeleteRowAsync(row, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error(ex, "QRS silme başarısız: {Row}", row);
                row.SetResult(RowStatus.Error, $"QRS silme hatası: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Yalnızca yetki/erişim kaynaklı hatalarda servis hesabına geçilir. Ağ hatası, zaman aşımı gibi
    /// durumlarda servis hesabı da başarısız olacağı için denenmez.
    /// </summary>
    private bool CanFallBackToServiceAccount(QlikIdentity owner, Exception? error)
    {
        if (!_fallbackToServiceAccount) return false;
        if (owner.Matches(_engine.ServiceAccount)) return false;
        return error is EngineException or UnauthorizedAccessException or InvalidOperationException;
    }

    private async Task DeleteRowAsync(SheetRow row, CancellationToken ct)
    {
        var id = row.QrsObjectId ?? throw new InvalidOperationException("QRS object id yok");

        // Silmeden hemen önce tekrar kontrol
        var current = await _qrs.GetAppObjectAsync(id, ct);
        if (!PassesRecheck(row, current, expectPublished: row.Action == DeleteAction.QrsUnpublishThenDelete))
            return;

        if (row.Action == DeleteAction.QrsUnpublishThenDelete)
        {
            await _qrs.UnpublishAppObjectAsync(id, ct);

            current = await _qrs.GetAppObjectAsync(id, ct);
            if (!PassesRecheck(row, current, expectPublished: false))
                return;
        }

        await _qrs.DeleteAppObjectAsync(id, ct);
        var via = row.BackupTakenAs is { } who && row.Owner is { } own && !who.Matches(own)
            ? $" (yedek servis hesabıyla alındı: {who})"
            : "";
        row.SetResult(RowStatus.Deleted, (row.Action == DeleteAction.QrsUnpublishThenDelete
            ? "QRS unpublish + DELETE"
            : "QRS DELETE") + via);
    }

    /// <summary>
    /// approved=false olmalı (aksi halde base sheet → HER ZAMAN atla) ve published beklenen değerde olmalı.
    /// </summary>
    private bool PassesRecheck(SheetRow row, QrsAppObject? current, bool expectPublished)
    {
        if (current is null)
        {
            row.SetResult(RowStatus.Error, "Silmeden önceki kontrolde sheet QRS'te bulunamadı (başkası silmiş olabilir)");
            return false;
        }

        row.SheetApproved = current.Approved;
        row.SheetPublished = current.Published;

        if (current.Approved)
        {
            row.Scenario = Scenario.D;
            row.SetResult(RowStatus.Skipped, $"{SheetClassifier.BaseSheetReason} (silmeden önceki kontrolde approved=true)");
            _log.Warning("Silmeden önce approved=true tespit edildi, atlandı: {Row}", row);
            return false;
        }

        if (current.Published != expectPublished)
        {
            row.SetResult(RowStatus.Skipped,
                $"Sheet durumu ön kontrolden sonra değişti (published={current.Published}); güvenlik için atlandı");
            _log.Warning("Sheet durumu değişti, atlandı: {Row}", row);
            return false;
        }

        return true;
    }

    private sealed class OwnerComparer : IEqualityComparer<QlikIdentity>
    {
        public static readonly OwnerComparer Instance = new();
        public bool Equals(QlikIdentity? x, QlikIdentity? y) => x is not null && y is not null && x.Matches(y);
        public int GetHashCode(QlikIdentity obj) =>
            HashCode.Combine(obj.UserDirectory.ToUpperInvariant(), obj.UserId.ToUpperInvariant());
    }
}

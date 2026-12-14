using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Input;
using QlikAppBackupPublisher.Models;
using QlikAppBackupPublisher.Processing;
using QlikAppBackupPublisher.Qlik;
using QlikAppBackupPublisher.Reporting;

namespace QlikAppBackupPublisher.Tests;

public class JobRunnerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qabp-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly QrsStream Target = new() { Id = Guid.NewGuid(), Name = "Yedek Uygulamalar" };

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* yoksay */ }
    }

    // ------------------------------------------------------------ sahte node'lar

    private sealed class FakeExportNode : IExportNode
    {
        public string Host => "work.sirket.local";
        public Dictionary<Guid, QrsApp> Apps { get; } = new();
        public List<string> Calls { get; } = new();
        public Exception? ExportError { get; set; }

        public Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct) =>
            Task.FromResult(Apps.TryGetValue(appId, out var a) ? a : null);

        public Task<IReadOnlyList<QrsApp>> GetAppsByOwnerAsync(QlikIdentity owner, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<QrsApp>>(Apps.Values.Where(a => owner.HasDirectory
                ? owner.Matches(a.Owner!.UserDirectory, a.Owner.UserId)
                : string.Equals(owner.UserId, a.Owner!.UserId, StringComparison.OrdinalIgnoreCase)).ToList());

        public async Task<long> ExportAppAsync(Guid appId, string targetFile, bool skipData, CancellationToken ct)
        {
            Calls.Add($"export:{appId}:skipData={skipData}");
            if (ExportError is not null) throw ExportError;
            Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
            await File.WriteAllBytesAsync(targetFile, [1, 2, 3], ct);
            return 3;
        }
    }

    private sealed class FakePublishNode : IPublishNode
    {
        public string Host => "stream.sirket.local";
        public List<QrsApp> StreamApps { get; } = new();
        public List<string> Calls { get; } = new();
        public Guid NextCopyId { get; set; } = Guid.NewGuid();
        public bool FailPublish { get; set; }
        /// <summary>İlk N publish çağrısı QRS'in "500 ... Composite not found" yanıtını döndürür.</summary>
        public int PublishNotFoundCount { get; set; }
        /// <summary>true: hata dönen publish sunucuda yine de gerçekleşmiş olur.</summary>
        public bool NotFoundButPublished { get; set; }
        /// <summary>Upload sonrası app ilk N GET'te görünmez.</summary>
        public int InvisibleGets { get; set; }
        public Dictionary<Guid, QrsApp> Apps { get; } = new();

        public Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct)
        {
            if (InvisibleGets > 0) { InvisibleGets--; return Task.FromResult<QrsApp?>(null); }
            return Task.FromResult(Apps.TryGetValue(appId, out var a) ? a : null);
        }

        public Task<IReadOnlyList<QrsStream>> GetStreamsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<QrsStream>>([Target, new QrsStream { Id = Guid.NewGuid(), Name = "Diğer" }]);

        public Task<IReadOnlyList<QrsApp>> GetAppsInStreamAsync(Guid streamId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<QrsApp>>(StreamApps);

        public Task<QrsApp> UploadAppAsync(string qvfFile, string name, CancellationToken ct)
        {
            Assert.True(File.Exists(qvfFile));
            Calls.Add($"upload:{name}");
            var app = new QrsApp { Id = NextCopyId, Name = name };
            Apps[app.Id] = app;
            return Task.FromResult(app);
        }

        public Task ChangeAppOwnerAsync(Guid appId, Guid ownerUserId, CancellationToken ct)
        {
            Calls.Add($"owner:{appId}:{ownerUserId}");
            return Task.CompletedTask;
        }

        public Task<QrsApp> PublishAppAsync(Guid appId, Guid streamId, string name, CancellationToken ct)
        {
            Calls.Add($"publish:{appId}:{streamId}:{name}");
            if (FailPublish) throw new InvalidOperationException("publish hatası");
            if (PublishNotFoundCount > 0)
            {
                PublishNotFoundCount--;
                if (NotFoundButPublished) MarkPublished(appId, streamId);
                throw new QrsException(System.Net.HttpStatusCode.InternalServerError,
                    "PUT publish başarısız: HTTP 500 Internal Server Error {\"message\":\"Not Found 404 Composite not found\"}");
            }
            MarkPublished(appId, streamId);
            return Task.FromResult(new QrsApp { Id = appId, Name = name, Published = true });
        }

        private void MarkPublished(Guid appId, Guid streamId)
        {
            if (Apps.TryGetValue(appId, out var a))
            {
                a.Published = true;
                a.Stream = new QrsStream { Id = streamId };
            }
        }

        public Task ReplaceAppAsync(Guid sourceAppId, Guid targetAppId, CancellationToken ct)
        {
            Calls.Add($"replace:{sourceAppId}:{targetAppId}");
            return Task.CompletedTask;
        }

        public Task DeleteAppAsync(Guid appId, CancellationToken ct)
        {
            Calls.Add($"delete:{appId}");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeReport : IReportWriter
    {
        public List<WorkItem>? Items { get; private set; }
        public RunSummary? Summary { get; private set; }
        public void Write(string path, IReadOnlyList<WorkItem> items, RunSummary summary)
        {
            Items = items.ToList();
            Summary = summary;
        }
    }

    private sealed class ListSource(Func<List<WorkItem>> items) : IWorkItemSource
    {
        public string Describe() => "test";
        public Task<List<WorkItem>> LoadAsync(IExportNode exportNode, CancellationToken ct) => Task.FromResult(items());
    }

    // ------------------------------------------------------------ yardımcılar

    private static QrsApp NewApp(string name, string user = "a1", bool published = false) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        Published = published,
        Stream = published ? new QrsStream { Id = Guid.NewGuid(), Name = "Satış" } : null,
        Owner = new QrsUser { Id = Guid.NewGuid(), UserDirectory = "SIRKET", UserId = user }
    };

    private static WorkItem ItemFor(QrsApp app, int row = 2) => new()
    {
        SourceRow = row,
        InputUser = app.Owner!.ToString(),
        AppIdRaw = app.Id.ToString(),
        AppId = app.Id,
        App = app,
        ExpectedOwner = new QlikIdentity(app.Owner.UserDirectory, app.Owner.UserId)
    };

    private ProcessingSettings Processing(int max = 100) => new()
    {
        BackupFolder = Path.Combine(_root, "backups"),
        ReportFolder = Path.Combine(_root, "reports"),
        StateFolder = Path.Combine(_root, "state"),
        MaxAppsPerRun = max,
        SkipReportWhenNothingChanged = false,
        PublishRetryDelaySeconds = 0,
        PublishRetryCount = 3,
        ImportVisibleTimeoutSeconds = 5
    };

    private (JobRunner Runner, FakeExportNode Export, FakePublishNode Publish, FakeReport Report) Create(
        Func<List<WorkItem>> items, ExcelJobSettings? settings = null, ProcessingSettings? processing = null,
        string? answer = "EVET", FakeExportNode? export = null, FakePublishNode? publish = null)
    {
        settings ??= new ExcelJobSettings { NameTemplate = "{AppName}", TargetStream = Target.Name };
        export ??= new FakeExportNode();
        publish ??= new FakePublishNode();
        var report = new FakeReport();
        var runner = new JobRunner(JobKind.Excel, settings, processing ?? Processing(), new ListSource(items),
            export, publish, report, () => answer, () => new DateTime(2026, 12, 11, 10, 0, 0));
        return (runner, export, publish, report);
    }

    private static FakeExportNode ExportWith(params QrsApp[] apps)
    {
        var e = new FakeExportNode();
        foreach (var a in apps) e.Apps[a.Id] = a;
        return e;
    }

    // ------------------------------------------------------------ testler

    [Fact]
    public async Task DryRun_plans_and_changes_nothing()
    {
        var app = NewApp("Rapor");
        var (runner, export, publish, report) = Create(() => [ItemFor(app)], export: ExportWith(app));

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: false, Yes: false, Force: false), CancellationToken.None);

        Assert.Equal(RunOutcome.Success, outcome);
        Assert.Empty(export.Calls);
        Assert.Empty(publish.Calls);
        var item = Assert.Single(report.Items!);
        Assert.Equal(ItemStatus.Planned, item.Status);
        Assert.Equal(PlannedAction.Publish, item.Action);
        Assert.Equal("Rapor", item.TargetName);
    }

    [Fact]
    public async Task Execute_exports_without_data_on_work_and_imports_publishes_on_stream()
    {
        var app = NewApp("Rapor");
        var (runner, export, publish, report) = Create(() => [ItemFor(app)], export: ExportWith(app));

        var outcome = await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(RunOutcome.Success, outcome);
        Assert.Equal(new[] { $"export:{app.Id}:skipData=True" }, export.Calls);
        Assert.Equal(new[]
        {
            "upload:Rapor",
            $"owner:{publish.NextCopyId}:{app.Owner!.Id}",
            $"publish:{publish.NextCopyId}:{Target.Id}:Rapor"
        }, publish.Calls);

        var item = Assert.Single(report.Items!);
        Assert.Equal(ItemStatus.Done, item.Status);
        Assert.Equal(publish.NextCopyId, item.ResultAppId);
        Assert.True(File.Exists(item.BackupFile));
        Assert.True(File.Exists(Path.ChangeExtension(item.BackupFile!, ".json")));
        Assert.Equal(Path.Combine(_root, "backups", "a1"), Path.GetDirectoryName(item.BackupFile));
        Assert.EndsWith($"Rapor_{app.Id:D}_20261211_100000.qvf", item.BackupFile);
    }

    [Fact]
    public async Task Second_run_skips_already_processed_unless_forced()
    {
        var app = NewApp("Rapor");
        var export = ExportWith(app);
        var (first, _, _, _) = Create(() => [ItemFor(app)], export: export);
        await first.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        var (second, _, publish2, report2) = Create(() => [ItemFor(app)], export: export);
        await second.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);
        Assert.Empty(publish2.Calls);
        Assert.Contains("Daha önce işlendi", Assert.Single(report2.Items!).Reason);

        var (third, _, _, report3) = Create(() => [ItemFor(app)], export: export);
        await third.RunAsync(new RunOptions(null, false, false, Force: true), CancellationToken.None);
        Assert.Equal(ItemStatus.Planned, Assert.Single(report3.Items!).Status);
    }

    [Fact]
    public async Task Existing_name_in_target_is_skipped_by_default()
    {
        var app = NewApp("Rapor");
        var publish = new FakePublishNode();
        publish.StreamApps.Add(new QrsApp { Id = Guid.NewGuid(), Name = "rapor" });
        var (runner, _, _, report) = Create(() => [ItemFor(app)], export: ExportWith(app), publish: publish);

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(ItemStatus.Skipped, Assert.Single(report.Items!).Status);
        Assert.Empty(publish.Calls);
    }

    [Fact]
    public async Task Replace_mode_replaces_target_and_deletes_temporary_copy()
    {
        var app = NewApp("Rapor");
        var existing = new QrsApp { Id = Guid.NewGuid(), Name = "Rapor" };
        var publish = new FakePublishNode();
        publish.StreamApps.Add(existing);
        var settings = new ExcelJobSettings { NameTemplate = "{AppName}", TargetStream = Target.Name, WhenTargetExists = ExistingTargetMode.Replace };
        var (runner, _, _, report) = Create(() => [ItemFor(app)], settings, export: ExportWith(app), publish: publish);

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(new[]
        {
            "upload:Rapor",
            $"replace:{publish.NextCopyId}:{existing.Id}",
            $"delete:{publish.NextCopyId}"
        }, publish.Calls);
        var item = Assert.Single(report.Items!);
        Assert.Equal(ItemStatus.Done, item.Status);
        Assert.Equal(existing.Id, item.ResultAppId);
    }

    [Fact]
    public async Task Publish_failure_deletes_imported_copy_and_reports_error()
    {
        var app = NewApp("Rapor");
        var publish = new FakePublishNode { FailPublish = true };
        var (runner, _, _, report) = Create(() => [ItemFor(app)], export: ExportWith(app), publish: publish);

        var outcome = await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(RunOutcome.CompletedWithErrors, outcome);
        Assert.Equal($"delete:{publish.NextCopyId}", publish.Calls[^1]);
        var item = Assert.Single(report.Items!);
        Assert.Equal(ItemStatus.Error, item.Status);
        Assert.NotNull(item.BackupFile); // yedek yine de alınmış olur
    }

    [Fact]
    public async Task Export_failure_does_not_touch_stream_node()
    {
        var app = NewApp("Rapor");
        var export = ExportWith(app);
        export.ExportError = new IOException("disk dolu");
        var (runner, _, publish, report) = Create(() => [ItemFor(app)], export: export);

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Empty(publish.Calls);
        Assert.Equal(ItemStatus.Error, Assert.Single(report.Items!).Status);
    }

    [Fact]
    public async Task Original_mode_publishes_source_app_and_rejects_published_ones()
    {
        var work = NewApp("Taslak");
        var published = NewApp("Yayında", published: true);
        var settings = new ExcelJobSettings { NameTemplate = "{AppName}", TargetStream = Target.Name, PublishMode = PublishMode.OriginalApp };
        var (runner, _, publish, report) = Create(() => [ItemFor(work, 2), ItemFor(published, 3)], settings,
            export: ExportWith(work, published));

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(new[] { $"publish:{work.Id}:{Target.Id}:Taslak" }, publish.Calls);
        Assert.Equal(ItemStatus.Done, report.Items![0].Status);
        Assert.Equal(ItemStatus.Error, report.Items[1].Status);
    }

    [Fact]
    public async Task Safety_limit_aborts_before_any_export()
    {
        var a = NewApp("A");
        var b = NewApp("B");
        var (runner, export, publish, report) = Create(() => [ItemFor(a, 2), ItemFor(b, 3)],
            processing: Processing(max: 1), export: ExportWith(a, b));

        var outcome = await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(RunOutcome.Fatal, outcome);
        Assert.Empty(export.Calls);
        Assert.Empty(publish.Calls);
        Assert.Contains("Emniyet", report.Summary!.Note);
    }

    [Fact]
    public async Task Same_target_name_twice_in_one_run_is_error()
    {
        var a = NewApp("Rapor", "a1");
        var b = NewApp("Rapor", "b2");
        var (runner, _, _, report) = Create(() => [ItemFor(a, 2), ItemFor(b, 3)], export: ExportWith(a, b));

        await runner.RunAsync(new RunOptions(null, false, false, false), CancellationToken.None);

        Assert.Equal(ItemStatus.Planned, report.Items![0].Status);
        Assert.Equal(ItemStatus.Error, report.Items[1].Status);
        Assert.Contains("{OwnerUserId}", report.Items[1].Reason);
    }

    [Fact]
    public async Task Declined_confirmation_aborts()
    {
        var app = NewApp("Rapor");
        var (runner, export, _, _) = Create(() => [ItemFor(app)], answer: "hayır", export: ExportWith(app));

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: true, Yes: false, Force: false), CancellationToken.None);

        Assert.Equal(RunOutcome.Aborted, outcome);
        Assert.Empty(export.Calls);
    }

    [Fact]
    public void ResolveStream_by_name_or_id()
    {
        var streams = new List<QrsStream> { Target, new() { Id = Guid.NewGuid(), Name = "Diğer" } };
        Assert.Equal(Target.Id, JobRunner.ResolveStream(streams, "yedek uygulamalar").Id);
        Assert.Equal(Target.Id, JobRunner.ResolveStream(streams, Target.Id.ToString()).Id);
        Assert.Throws<InvalidOperationException>(() => JobRunner.ResolveStream(streams, "Yok"));
    }

    [Fact]
    public async Task Leavers_source_lists_unpublished_apps_of_each_user()
    {
        var w1 = NewApp("W1", "a1");
        var p1 = NewApp("P1", "a1", published: true);
        var onlyPublished = NewApp("P2", "b2", published: true);
        var export = ExportWith(w1, p1, onlyPublished);
        var settings = new LeaversJobSettings { DefaultUserDirectory = "SIRKET", TargetStream = Target.Name };
        IReadOnlyList<LeaverRecord> rows =
        [
            new(1, "SIRKET", "a1"),
            new(2, "", "a1"),        // aynı kullanıcı, tekrar
            new(3, "", "b2"),
            new(4, "", "c3"),        // app'i yok
            new(5, "", "x'y")        // geçersiz
        ];
        var source = new LeaversWorkItemSource(_ => Task.FromResult(rows), "test", settings);

        var items = await source.LoadAsync(export, CancellationToken.None);

        var open = items.Where(i => i.IsOpen).ToList();
        Assert.Equal(w1.Id, Assert.Single(open).AppId);
        Assert.Contains(items, i => i.InputUser == "b2" && i.Status == ItemStatus.Skipped && i.Reason.Contains("yayınlanmamış"));
        Assert.Contains(items, i => i.InputUser == "c3" && i.Reason == "Kullanıcının app'i yok");
        Assert.Contains(items, i => i.Status == ItemStatus.Error);
    }

    [Fact]
    public async Task Leavers_without_directory_column_take_apps_from_all_allowed_directories()
    {
        var a = NewApp("A", "a1");
        a.Owner!.UserDirectory = "SIRKET";
        var b = NewApp("B", "a1");
        b.Owner!.UserDirectory = "SIRKETNET";
        var c = NewApp("C", "a1");
        c.Owner!.UserDirectory = "BASKA";
        var settings = new LeaversJobSettings { UserDirectories = ["SIRKET", "SIRKETNET"], TargetStream = Target.Name };
        IReadOnlyList<LeaverRecord> rows = [new(1, "", "a1")];
        var source = new LeaversWorkItemSource(_ => Task.FromResult(rows), "test", settings);

        var items = await source.LoadAsync(ExportWith(a, b, c), CancellationToken.None);

        Assert.Equal<string>(new[] { "A", "B" }, items.Select(i => i.App!.Name).OrderBy(n => n));
    }

    [Fact]
    public async Task Default_name_appends_owner_sicil_and_app_id()
    {
        var app = NewApp("Rapor", "9026098");
        var (runner, _, _, report) = Create(() => [ItemFor(app)], new ExcelJobSettings { TargetStream = Target.Name }, export: ExportWith(app));

        await runner.RunAsync(new RunOptions(null, false, false, false), CancellationToken.None);

        Assert.Equal($"Rapor_9026098_{app.Id:D}", Assert.Single(report.Items!).TargetName);
    }

    [Fact]
    public void Backups_of_same_user_share_one_folder()
    {
        var a = NewApp("A", "9026098");
        var b = NewApp("B", "9026098");
        var first = JobRunner.BackupPath(_root, a, new DateTime(2026, 12, 14, 10, 0, 0));
        var second = JobRunner.BackupPath(_root, b, new DateTime(2026, 12, 20, 9, 30, 5));
        Assert.Equal(Path.Combine(_root, "9026098"), Path.GetDirectoryName(first));
        Assert.Equal(Path.GetDirectoryName(first), Path.GetDirectoryName(second));
        Assert.EndsWith($"B_{b.Id:D}_20261220_093005.qvf", second);
    }

    [Fact]
    public async Task Publish_not_found_is_retried_and_succeeds()
    {
        var app = NewApp("Rapor");
        var publish = new FakePublishNode { PublishNotFoundCount = 2, InvisibleGets = 1 };
        var (runner, _, _, report) = Create(() => [ItemFor(app)], export: ExportWith(app), publish: publish);

        var outcome = await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(RunOutcome.Success, outcome);
        Assert.Equal(3, publish.Calls.Count(c => c.StartsWith("publish:")));
        Assert.DoesNotContain(publish.Calls, c => c.StartsWith("delete:"));
        Assert.Equal(ItemStatus.Done, Assert.Single(report.Items!).Status);
    }

    [Fact]
    public async Task Publish_that_succeeded_on_server_despite_error_is_not_repeated()
    {
        var app = NewApp("Rapor");
        var publish = new FakePublishNode { PublishNotFoundCount = 1, NotFoundButPublished = true };
        var (runner, _, _, report) = Create(() => [ItemFor(app)], export: ExportWith(app), publish: publish);

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        Assert.Equal(1, publish.Calls.Count(c => c.StartsWith("publish:")));
        Assert.Equal(ItemStatus.Done, Assert.Single(report.Items!).Status);
    }

    [Fact]
    public async Task Persistent_not_found_fails_with_step_name_and_removes_copy()
    {
        var app = NewApp("Rapor");
        var publish = new FakePublishNode { PublishNotFoundCount = 99 };
        var (runner, _, _, report) = Create(() => [ItemFor(app)], export: ExportWith(app), publish: publish);

        await runner.RunAsync(new RunOptions(null, true, true, false), CancellationToken.None);

        var item = Assert.Single(report.Items!);
        Assert.Equal(ItemStatus.Error, item.Status);
        Assert.Contains("publish adımında hata", item.Reason);
        Assert.Equal($"delete:{publish.NextCopyId}", publish.Calls[^1]);
    }
}

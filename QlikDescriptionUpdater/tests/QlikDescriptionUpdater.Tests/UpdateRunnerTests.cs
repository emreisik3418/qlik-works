using System.Net;
using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Models;
using QlikDescriptionUpdater.Processing;
using QlikDescriptionUpdater.Qlik;
using QlikDescriptionUpdater.Source;

namespace QlikDescriptionUpdater.Tests;

public class UpdateRunnerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "qdu-tests-" + Guid.NewGuid().ToString("N"));

    private sealed class FakeSource(params SourceRecord[] records) : IDescriptionSource
    {
        public Exception? Error { get; set; }
        public Task<IReadOnlyList<SourceRecord>> ReadAsync(CancellationToken ct) =>
            Error is null ? Task.FromResult<IReadOnlyList<SourceRecord>>(records) : Task.FromException<IReadOnlyList<SourceRecord>>(Error);
    }

    private sealed class FakeStore : IAppDescriptionStore
    {
        public Dictionary<Guid, QrsApp> Apps { get; } = new();
        public Dictionary<Guid, Exception> Errors { get; } = new();
        public List<Guid> Updates { get; } = new();

        public Task<QrsApp?> GetAppAsync(Guid appId, CancellationToken ct) =>
            Task.FromResult(Apps.TryGetValue(appId, out var a) ? a : null);

        public Task UpdateAppDescriptionAsync(Guid appId, string newDescription, string? expectedCurrent, CancellationToken ct)
        {
            if (Errors.TryGetValue(appId, out var e)) throw e;
            lock (Updates) Updates.Add(appId);
            Apps[appId].Description = newDescription;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeReport : IReportWriter
    {
        public IReadOnlyList<DescriptionRow>? Rows { get; private set; }
        public int Writes { get; private set; }
        public void Write(string outputPath, IReadOnlyList<DescriptionRow> rows, string modeText, string sourceText)
        {
            Rows = rows;
            Writes++;
        }
    }

    private (UpdateRunner Runner, FakeStore Store, FakeReport Report) Create(FakeSource source, int maxUpdates = 0, string confirm = "EVET")
    {
        var settings = new AppSettings();
        settings.Processing.BackupFolder = Path.Combine(_temp, "backups");
        settings.Processing.ReportFolder = Path.Combine(_temp, "reports");
        settings.Processing.MaxUpdatesPerRun = maxUpdates;
        var store = new FakeStore();
        var report = new FakeReport();
        return (new UpdateRunner(settings, source, "test", store, report, () => confirm), store, report);
    }

    private static SourceRecord Rec(int n, Guid id, string? desc) => new(n, id.ToString(), desc);

    [Fact]
    public async Task DryRun_compares_but_writes_nothing()
    {
        Guid same = Guid.NewGuid(), diff = Guid.NewGuid(), missing = Guid.NewGuid();
        var (runner, store, report) = Create(new FakeSource(Rec(1, same, "Aynı"), Rec(2, diff, "Yeni"), Rec(3, missing, "x")));
        store.Apps[same] = new QrsApp { Id = same, Name = "A", Description = "Aynı\r\n" };
        store.Apps[diff] = new QrsApp { Id = diff, Name = "B", Description = "Eski", Stream = new QrsStream { Name = "Finans" } };

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: false, AssumeYes: false), CancellationToken.None);

        Assert.Equal(RunOutcome.CompletedWithErrors, outcome);
        Assert.Empty(store.Updates);
        Assert.Equal(RowStatus.Unchanged, report.Rows![0].Status);
        Assert.Equal(RowStatus.WouldUpdate, report.Rows[1].Status);
        Assert.Equal("Finans", report.Rows[1].StreamName);
        Assert.Equal(RowStatus.Error, report.Rows[2].Status);
    }

    [Fact]
    public async Task Execute_updates_backs_up_and_handles_errors()
    {
        Guid ok = Guid.NewGuid(), conflict = Guid.NewGuid(), raced = Guid.NewGuid();
        var (runner, store, report) = Create(new FakeSource(Rec(1, ok, "Yeni"), Rec(2, conflict, "c2"), Rec(3, raced, "d2")));
        store.Apps[ok] = new QrsApp { Id = ok, Description = "Eski" };
        store.Apps[conflict] = new QrsApp { Id = conflict, Description = "c" };
        store.Apps[raced] = new QrsApp { Id = raced, Description = "d" };
        store.Errors[conflict] = new QrsException(HttpStatusCode.Conflict, "409");
        store.Errors[raced] = new DescriptionChangedException("biri değiştirdi");

        await runner.RunAsync(new RunOptions(null, Execute: true, AssumeYes: true), CancellationToken.None);

        Assert.Equal(new[] { ok }, store.Updates);
        Assert.Equal(RowStatus.Updated, report.Rows![0].Status);
        Assert.Equal(RowStatus.Error, report.Rows[1].Status);
        Assert.Equal(RowStatus.Skipped, report.Rows[2].Status);
        var backup = Assert.Single(Directory.GetFiles(Path.Combine(_temp, "backups")));
        Assert.Contains("\"oldDescription\": \"Eski\"", File.ReadAllText(backup));
    }

    [Fact]
    public async Task Rerun_with_no_changes_writes_no_report()
    {
        var id = Guid.NewGuid();
        var (runner, store, report) = Create(new FakeSource(Rec(1, id, "Aynı")));
        store.Apps[id] = new QrsApp { Id = id, Description = "Aynı" };

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: true, AssumeYes: true), CancellationToken.None);

        Assert.Equal(RunOutcome.Success, outcome);
        Assert.Equal(0, report.Writes);
    }

    [Fact]
    public async Task Safety_limit_blocks_all_updates()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var (runner, store, report) = Create(new FakeSource(Rec(1, a, "x"), Rec(2, b, "y")), maxUpdates: 1);
        store.Apps[a] = new QrsApp { Id = a, Description = "" };
        store.Apps[b] = new QrsApp { Id = b, Description = "" };

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: true, AssumeYes: true), CancellationToken.None);

        Assert.Equal(RunOutcome.Fatal, outcome);
        Assert.Empty(store.Updates);
        Assert.All(report.Rows!, r => Assert.Equal(RowStatus.Skipped, r.Status));
    }

    [Fact]
    public async Task No_confirmation_changes_nothing()
    {
        var id = Guid.NewGuid();
        var (runner, store, _) = Create(new FakeSource(Rec(1, id, "Yeni")), confirm: "hayır");
        store.Apps[id] = new QrsApp { Id = id, Description = "Eski" };

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: true, AssumeYes: false), CancellationToken.None);

        Assert.Equal(RunOutcome.Aborted, outcome);
        Assert.Empty(store.Updates);
    }

    [Fact]
    public async Task Source_failure_is_fatal_and_touches_nothing()
    {
        var source = new FakeSource { Error = new InvalidOperationException("ORA-12541") };
        var (runner, store, report) = Create(source);

        var outcome = await runner.RunAsync(new RunOptions(null, Execute: true, AssumeYes: true), CancellationToken.None);

        Assert.Equal(RunOutcome.Fatal, outcome);
        Assert.Empty(store.Updates);
        Assert.Equal(0, report.Writes);
    }

    public void Dispose()
    {
        if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true);
    }
}

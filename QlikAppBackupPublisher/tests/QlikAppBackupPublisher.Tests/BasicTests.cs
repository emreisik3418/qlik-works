using System.Data;
using QlikAppBackupPublisher.Configuration;
using QlikAppBackupPublisher.Credentials;
using QlikAppBackupPublisher.Input;
using QlikAppBackupPublisher.Models;
using QlikAppBackupPublisher.Processing;
using QlikAppBackupPublisher.Qlik;

namespace QlikAppBackupPublisher.Tests;

public class QlikIdentityTests
{
    [Theory]
    [InlineData(@"SIRKET\a12345", null, "SIRKET", "a12345")]
    [InlineData("a12345", "SIRKET", "SIRKET", "a12345")]
    [InlineData(@" SIRKET \ a12345 ", null, "SIRKET", "a12345")]
    [InlineData("UserDirectory=INTERNAL; UserId=sa_api", null, "INTERNAL", "sa_api")]
    public void TryParse_accepts_supported_forms(string text, string? dir, string expectedDir, string expectedId)
    {
        Assert.True(QlikIdentity.TryParse(text, dir, out var id, out var error), error);
        Assert.Equal(expectedDir, id.UserDirectory);
        Assert.Equal(expectedId, id.UserId);
    }

    [Theory]
    [InlineData("", "SIRKET")]
    [InlineData("a12345", "")]          // dizin yok
    [InlineData(@"SIRKET\", null)]      // kullanıcı yok
    [InlineData("o'brien", "SIRKET")]   // QRS filtresini bozabilecek karakter
    [InlineData(@"A\B\C", null)]
    public void TryParse_rejects_invalid(string text, string? dir) =>
        Assert.False(QlikIdentity.TryParse(text, dir, out _, out _));

    [Fact]
    public void Matches_is_case_insensitive() =>
        Assert.True(new QlikIdentity("SIRKET", "A12345").Matches("sirket", "a12345"));

    [Fact]
    public void Header_value_format() =>
        Assert.Equal("UserDirectory=SIRKET; UserId=svc_qlik", new QlikIdentity("SIRKET", "svc_qlik").ToHeaderValue());
}

public class NodeResolverTests
{
    private static QrsServerNode Node(string name, string host, params string[] tags) =>
        new() { Id = Guid.NewGuid(), Name = name, HostName = host, Tags = tags.Select(t => new QrsTag { Name = t }).ToList() };

    private static readonly List<QrsServerNode> Nodes =
    [
        Node("central", "qlik-c.sirket.local", "Central"),
        Node("rim-work", "qlik-w.sirket.local", "Work"),
        Node("rim-stream1", "qlik-s2.sirket.local", "Stream", "Hub"),
        Node("rim-stream2", "qlik-s1.sirket.local", "stream")
    ];

    [Fact]
    public void Picks_node_by_tag()
    {
        var (host, _) = NodeResolver.Pick(Nodes, "Work", null, MultipleNodeMode.First, "Export");
        Assert.Equal("qlik-w.sirket.local", host);
    }

    [Fact]
    public void Multiple_matches_pick_first_by_host_name_case_insensitive_tag()
    {
        var (host, _) = NodeResolver.Pick(Nodes, "STREAM", null, MultipleNodeMode.First, "Publish");
        Assert.Equal("qlik-s1.sirket.local", host);
    }

    [Fact]
    public void Multiple_matches_error_mode_throws() =>
        Assert.Throws<InvalidOperationException>(() => NodeResolver.Pick(Nodes, "Stream", null, MultipleNodeMode.Error, "Publish"));

    [Fact]
    public void Missing_tag_throws_with_node_list()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => NodeResolver.Pick(Nodes, "Yok", null, MultipleNodeMode.First, "Export"));
        Assert.Contains("rim-work", ex.Message);
    }

    [Fact]
    public void Override_wins_without_node_list()
    {
        var (host, source) = NodeResolver.Pick(null, "Work", "manual.sirket.local", MultipleNodeMode.First, "Export");
        Assert.Equal("manual.sirket.local", host);
        Assert.Equal("override", source);
    }
}

public class NameTemplateTests
{
    private static readonly QrsApp App = new()
    {
        Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        Name = "Satış Raporu",
        Owner = new QrsUser { Id = Guid.NewGuid(), UserDirectory = "SIRKET", UserId = "a12345", Name = "Ali Veli" }
    };

    [Fact]
    public void Render_replaces_tokens() =>
        Assert.Equal("Satış Raporu (a12345) - Ali Veli - 20261211 - SIRKET",
            NameTemplate.Render("{AppName} ({OwnerUserId}) - {OwnerName} - {Date} - {OwnerUserDirectory}", App, new DateTime(2026, 12, 11)));

    [Fact]
    public void Render_empty_result_falls_back_to_app_name() =>
        Assert.Equal("Satış Raporu", NameTemplate.Render("  ", App, DateTime.Now));

    [Theory]
    [InlineData("a/b:c*d?", "a_b_c_d_")]
    [InlineData("  ", "_")]
    [InlineData("Rapor.", "Rapor")]
    public void SafeFileName_replaces_invalid_chars(string input, string expected) =>
        Assert.Equal(expected, NameTemplate.SafeFileName(input));
}

public class ExcelValidationTests
{
    private static WorkItem Row(int r, string user, string app) => new() { SourceRow = r, InputUser = user, AppIdRaw = app };

    [Fact]
    public void Valid_row_sets_app_and_owner()
    {
        var item = Row(2, "a12345", "{11111111-2222-3333-4444-555555555555}");
        ExcelListReader.Validate(item, ["SIRKET"], new Dictionary<Guid, int>());
        Assert.True(item.IsOpen);
        Assert.Equal(Guid.Parse("11111111-2222-3333-4444-555555555555"), item.AppId);
        Assert.Equal(new QlikIdentity("SIRKET", "a12345"), item.ExpectedOwner);
    }

    [Theory]
    [InlineData("a12345", "", "AppId boş")]
    [InlineData("a12345", "xyz", "Geçersiz AppId")]
    [InlineData("", "11111111222233334444555555555555", "Kullanıcı boş")]
    public void Invalid_rows_are_errors(string user, string app, string reason)
    {
        var item = Row(2, user, app);
        ExcelListReader.Validate(item, ["SIRKET"], new Dictionary<Guid, int>());
        Assert.Equal(ItemStatus.Error, item.Status);
        Assert.Contains(reason, item.Reason);
    }

    [Fact]
    public void Duplicate_app_is_skipped()
    {
        var seen = new Dictionary<Guid, int>();
        var a = Row(2, "a1", "11111111-2222-3333-4444-555555555555");
        var b = Row(3, "a1", "11111111222233334444555555555555");
        ExcelListReader.Validate(a, ["SIRKET"], seen);
        ExcelListReader.Validate(b, ["SIRKET"], seen);
        Assert.True(a.IsOpen);
        Assert.Equal(ItemStatus.Skipped, b.Status);
        Assert.Contains("satır: 2", b.Reason);
    }

    [Fact]
    public void Owner_mismatch_is_error_or_warning()
    {
        var app = new QrsApp { Id = Guid.NewGuid(), Owner = new QrsUser { UserDirectory = "SIRKET", UserId = "b2" } };

        var strict = new WorkItem { ExpectedOwner = new QlikIdentity("SIRKET", "a1") };
        ExcelWorkItemSource.CheckOwner(strict, app, requireMatch: true, ["SIRKET"]);
        Assert.Equal(ItemStatus.Error, strict.Status);

        var loose = new WorkItem { ExpectedOwner = new QlikIdentity("SIRKET", "a1") };
        ExcelWorkItemSource.CheckOwner(loose, app, requireMatch: false, ["SIRKET"]);
        Assert.True(loose.IsOpen);
        Assert.Single(loose.Warnings);
    }
}

public class LeaverSourceTests
{
    [Fact]
    public async Task ReadRecords_reads_optional_directory_column()
    {
        var table = new DataTable();
        table.Columns.Add("user_id");
        table.Columns.Add("USER_DIRECTORY");
        table.Rows.Add(" a1 ", "SIRKET");
        table.Rows.Add("a2", DBNull.Value);

        var rows = await LeaverSource.ReadRecordsAsync(table.CreateDataReader(), "USER_DIRECTORY", "USER_ID", CancellationToken.None);
        Assert.Equal(2, rows.Count);
        Assert.Equal(new LeaverRecord(1, "SIRKET", "a1"), rows[0]);
        Assert.Equal(new LeaverRecord(2, "", "a2"), rows[1]);
    }

    [Fact]
    public async Task ReadRecords_without_directory_column_is_ok()
    {
        var table = new DataTable();
        table.Columns.Add("USER_ID");
        table.Rows.Add("a1");
        var rows = await LeaverSource.ReadRecordsAsync(table.CreateDataReader(), "USER_DIRECTORY", "USER_ID", CancellationToken.None);
        Assert.Equal("", rows[0].UserDirectory);
    }

    [Fact]
    public async Task ReadRecords_missing_user_column_throws()
    {
        var table = new DataTable();
        table.Columns.Add("X");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            LeaverSource.ReadRecordsAsync(table.CreateDataReader(), null, "USER_ID", CancellationToken.None));
    }

    [Fact]
    public void BuildConnectionString_adds_sbox_credentials()
    {
        var cs = LeaverSource.BuildConnectionString("Data Source=db:1521/ORCL", new Credential("QLIK_RO", "a;b"));
        var b = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = cs };
        Assert.Equal("QLIK_RO", b["User Id"]);
        Assert.Equal("a;b", b["Password"]);
    }

    [Fact]
    public void BuildConnectionString_rejects_mixed_sources() =>
        Assert.Throws<InvalidOperationException>(() =>
            LeaverSource.BuildConnectionString("Data Source=x;User Id=u", new Credential("u", "p")));

    [Fact]
    public void PrepareQuery_trims_oracle_semicolon() =>
        Assert.Equal("SELECT 1 FROM DUAL", LeaverSource.PrepareQuery(" SELECT 1 FROM DUAL; ", DbProvider.Oracle));
}

public class CredentialTests
{
    [Fact]
    public void Service_user_value_with_domain_parses()
    {
        var c = Credential.ParseSboxValue(@"SIRKET\svc_qlik;p;w", "t");
        Assert.Equal(@"SIRKET\svc_qlik", c.Username);
        Assert.Equal("p;w", c.Password);
        Assert.Equal(new QlikIdentity("SIRKET", "svc_qlik"), QlikIdentity.Parse(c.Username, "X"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("kullanici")]
    [InlineData(";sifre")]
    public void Bad_sbox_value_throws(string? value) =>
        Assert.Throws<CredentialException>(() => Credential.ParseSboxValue(value, "t"));
}

public class SettingsTests
{
    private static AppSettings Valid()
    {
        var s = new AppSettings();
        s.Qlik.Host = "https://qlik.sirket.local:4242/qrs";
        s.Qlik.ClientCertificatePath = "c.pfx";
        s.Qlik.IdentitySource = IdentitySource.Config;
        s.Qlik.UserDirectory = "SIRKET";
        s.Qlik.UserId = "svc";
        s.Database.CredentialSource = DbCredentialSource.ConnectionString;
        s.Database.ConnectionString = "Data Source=x;User Id=u;Password=p";
        s.ExcelJob.TargetStream = "A";
        s.LeaversJob.TargetStream = "B";
        return s;
    }

    [Fact]
    public void Valid_settings_pass_and_host_is_normalized()
    {
        var s = Valid();
        s.Validate(JobKind.Leavers);
        Assert.Equal("qlik.sirket.local", s.Qlik.Host);
    }

    [Fact]
    public void Sbox_identity_requires_service_user_target()
    {
        var s = Valid();
        s.Qlik.IdentitySource = IdentitySource.Sbox;
        s.Sbox.Endpoint = "http://sbox";
        s.Sbox.Username = "u";
        s.Sbox.Password = "p";
        var ex = Assert.Throws<InvalidOperationException>(() => s.Validate(JobKind.Excel));
        Assert.Contains("ServiceUserTarget", ex.Message);
    }

    [Fact]
    public void Original_app_with_service_user_owner_is_rejected()
    {
        var s = Valid();
        s.ExcelJob.PublishMode = PublishMode.OriginalApp;
        s.ExcelJob.OwnerMode = OwnerMode.ServiceUser;
        Assert.Throws<InvalidOperationException>(() => s.Validate(JobKind.Excel));
    }

    [Fact]
    public void Missing_node_tag_and_override_is_rejected()
    {
        var s = Valid();
        s.Nodes.ExportNodeTag = "";
        Assert.Throws<InvalidOperationException>(() => s.Validate(JobKind.Excel));
    }
}

public class StreamNameTests
{
    private static readonly QrsStream Leavers = new() { Id = Guid.NewGuid(), Name = "_WORK_İŞTEN AYRILANLAR" };   // İ tek karakter
    private static readonly QrsStream Workers = new() { Id = Guid.NewGuid(), Name = "_WORK_ÇALIŞANLAR" };

    [Theory]
    [InlineData("_WORK_İŞTEN AYRILANLAR")]          // birebir
    [InlineData("_WORK_İŞTEN AYRILANLAR")]        // ayrışık (I + nokta, S + çengel)
    [InlineData("_work_işten ayrılanlar")]                     // Türkçe küçük harf
    [InlineData("_WORK_İŞTEN  AYRILANLAR ")]   // bölünmez + çift boşluk
    [InlineData("_WORK_ISTEN AYRILANLAR")]                     // Türkçe karaktersiz (tek aksan duyarsız eşleşme)
    public void ResolveStream_tolerates_turkish_character_variants(string configured) =>
        Assert.Equal(Leavers.Id, JobRunner.ResolveStream([Leavers, Workers], configured).Id);

    [Fact]
    public void Not_found_message_lists_similar_streams_with_code_points()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => JobRunner.ResolveStream([Leavers, Workers], "_WORK_AYRILANLAR_ESKI"));
        Assert.Contains("[U+0130]", ex.Message);
        Assert.Contains(Leavers.Id.ToString(), ex.Message);
    }

    [Fact]
    public void Loose_match_with_two_candidates_is_ambiguous()
    {
        var other = new QrsStream { Id = Guid.NewGuid(), Name = "_WORK_ISTEN AYRILANLAR" };
        Assert.Equal(other.Id, JobRunner.ResolveStream([Leavers, other], "_WORK_ISTEN AYRILANLAR").Id); // birebir olan kazanır
        var third = new QrsStream { Id = Guid.NewGuid(), Name = "_WORK_İSTEN AYRILANLAR" };
        Assert.Throws<InvalidOperationException>(() => JobRunner.ResolveStream([Leavers, third], "_WORK_ISTEN AYRİLANLAR"));
    }
}

public class MultipleDirectoryTests
{
    private static readonly string[] Dirs = ["SIRKET", "SIRKETNET"];

    private static QrsApp AppOwnedBy(string dir, string user) =>
        new() { Id = Guid.NewGuid(), Name = "A", Owner = new QrsUser { Id = Guid.NewGuid(), UserDirectory = dir, UserId = user } };

    [Fact]
    public void User_without_directory_and_many_allowed_directories_is_directoryless()
    {
        Assert.True(QlikIdentity.TryParseUser("a1", Dirs, out var id, out _));
        Assert.False(id.HasDirectory);
        Assert.Equal("a1", id.ToString());
    }

    [Fact]
    public void Single_allowed_directory_is_used_directly()
    {
        Assert.True(QlikIdentity.TryParseUser("a1", ["SIRKET"], out var id, out _));
        Assert.Equal(new QlikIdentity("SIRKET", "a1"), id);
    }

    [Theory]
    [InlineData("SIRKET", true)]
    [InlineData("sirketnet", true)]
    [InlineData("BASKA", false)]
    public void Excel_owner_check_accepts_any_allowed_directory(string ownerDir, bool ok)
    {
        var item = new WorkItem { SourceRow = 2, InputUser = "a1", AppIdRaw = Guid.NewGuid().ToString() };
        ExcelListReader.Validate(item, Dirs, new Dictionary<Guid, int>());
        ExcelWorkItemSource.CheckOwner(item, AppOwnedBy(ownerDir, "a1"), requireMatch: true, Dirs);
        Assert.Equal(ok, item.IsOpen);
    }

    [Fact]
    public void Explicit_directory_in_list_must_match_exactly()
    {
        var item = new WorkItem { SourceRow = 2, InputUser = @"SIRKET\a1", AppIdRaw = Guid.NewGuid().ToString() };
        ExcelListReader.Validate(item, Dirs, new Dictionary<Guid, int>());
        ExcelWorkItemSource.CheckOwner(item, AppOwnedBy("SIRKETNET", "a1"), requireMatch: true, Dirs);
        Assert.Equal(ItemStatus.Error, item.Status);
    }

    [Fact]
    public void Empty_directory_list_accepts_any_directory()
    {
        var item = new WorkItem { SourceRow = 2, InputUser = "a1", AppIdRaw = Guid.NewGuid().ToString() };
        ExcelListReader.Validate(item, [], new Dictionary<Guid, int>());
        ExcelWorkItemSource.CheckOwner(item, AppOwnedBy("HERHANGI", "a1"), requireMatch: true, []);
        Assert.True(item.IsOpen);
    }

    [Fact]
    public void Legacy_default_directory_still_works()
    {
        var s = new ExcelJobSettings { DefaultUserDirectory = "SIRKET" };
        Assert.Equal<string>(new[] { "SIRKET" }, s.EffectiveUserDirectories);
        s.UserDirectories = ["X", " x ", "Y"];
        Assert.Equal<string>(new[] { "X", "Y" }, s.EffectiveUserDirectories);
    }
}

public class DbErrorHintTests
{
    [Fact]
    public void Ora01031_hint_names_session_user()
    {
        var hint = LeaverSource.ExplainDbError("ORA-01031: yetkiler yetersiz", "QLIK_RO");
        Assert.Contains("QLIK_RO", hint);
        Assert.Contains("WITH GRANT OPTION", hint);
    }

    [Fact]
    public void Other_errors_have_no_hint() =>
        Assert.Null(LeaverSource.ExplainDbError("ORA-12541: TNS:no listener", "X"));
}

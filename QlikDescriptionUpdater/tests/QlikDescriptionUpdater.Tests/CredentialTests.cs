using QlikDescriptionUpdater.Configuration;
using QlikDescriptionUpdater.Credentials;
using QlikDescriptionUpdater.Source;

namespace QlikDescriptionUpdater.Tests;

public class CredentialTests
{
    [Fact]
    public void ParseSboxValue_splits_on_first_semicolon()
    {
        var c = Credential.ParseSboxValue("QLIK_RO;pa;ss", "t");
        Assert.Equal("QLIK_RO", c.Username);
        Assert.Equal("pa;ss", c.Password);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("kullanici")]
    [InlineData(";sifre")]
    [InlineData("kullanici;")]
    public void ParseSboxValue_rejects_bad_format(string? value) =>
        Assert.Throws<CredentialException>(() => Credential.ParseSboxValue(value, "t"));

    [Fact]
    public void ToString_never_shows_secrets()
    {
        var text = new Credential("QLIK_RO", "GizliSifre1").ToString();
        Assert.False(text.Contains("QLIK_RO"));
        Assert.False(text.Contains("GizliSifre1"));
    }

    [Fact]
    public void BuildConnectionString_adds_credentials_with_quoting()
    {
        var cs = SqlDescriptionSource.BuildConnectionString("Data Source=dbhost:1521/ORCL", new Credential("QLIK_RO", "a;b=c"));
        var b = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = cs };

        Assert.Equal("dbhost:1521/ORCL", b["Data Source"]);
        Assert.Equal("QLIK_RO", b["User Id"]);
        Assert.Equal("a;b=c", b["Password"]);
    }

    [Fact]
    public void BuildConnectionString_without_credential_keeps_connection_string()
    {
        var cs = SqlDescriptionSource.BuildConnectionString("Data Source=x;User Id=u;Password=p", null);
        Assert.Contains("User Id=u", cs);
    }

    [Theory]
    [InlineData("Data Source=x;User Id=u")]
    [InlineData("Data Source=x;PASSWORD=p")]
    [InlineData("Server=x;uid=u")]
    public void BuildConnectionString_rejects_mixed_sources(string baseCs) =>
        Assert.Throws<InvalidOperationException>(() =>
            SqlDescriptionSource.BuildConnectionString(baseCs, new Credential("u", "p")));

    [Fact]
    public void Sbox_mode_requires_target_and_password()
    {
        var settings = new AppSettings();
        settings.Qlik.Host = "h";
        settings.Qlik.ClientCertificatePath = "c.pfx";
        settings.Source.ConnectionString = "Data Source=x";
        settings.Source.QueryFile = "q.sql";
        settings.Source.CredentialSource = DbCredentialSource.Sbox;
        settings.Sbox.Endpoint = "http://sbox/HsmService.svc";
        settings.Sbox.Username = "u";

        var ex = Assert.Throws<InvalidOperationException>(() => settings.Validate());
        Assert.Contains("Sbox:Password", ex.Message);
        Assert.Contains("Sbox:DbTarget", ex.Message);
    }

    [Fact]
    public async Task Provider_without_generated_proxy_gives_clear_error()
    {
        if (SboxCredentialProvider.IsProxyAvailable) return; // proxy üretilmiş makinede bu test anlamsız

        var provider = new SboxCredentialProvider(new SboxSettings { DbTarget = new SboxTarget { AppName = "A", SubAppName = "B", SensitiveDataName = "C" } });
        var ex = await Assert.ThrowsAsync<CredentialException>(() => provider.GetAsync(CancellationToken.None));
        Assert.Contains("generate-sbox-proxy", ex.Message);
    }
}

public class QlikHostTests
{
    [Theory]
    [InlineData("qlik.sirket.local", "qlik.sirket.local")]
    [InlineData(" https://qlik.sirket.local ", "qlik.sirket.local")]
    [InlineData("https://qlik.sirket.local/", "qlik.sirket.local")]
    [InlineData("https://qlik.sirket.local:4242/qrs/", "qlik.sirket.local")]
    [InlineData("qlik.sirket.local:4242", "qlik.sirket.local")]
    [InlineData("qlik.sirket.local/", "qlik.sirket.local")]
    public void NormalizeHost_keeps_only_server_name(string input, string expected) =>
        Assert.Equal(expected, QlikDescriptionUpdater.Configuration.QlikSettings.NormalizeHost(input));
}

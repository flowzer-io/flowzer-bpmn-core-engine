using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PostgreSqlStorageSystem;
using WebApiEngine.Diagnostics;
using WebApiEngine.Persistence;

namespace WebApiEngine.Tests;

public class PostgreSqlConnectionStringTest
{
    private const string Valid = "Host=fixture.invalid;Password=\"synthetic;x=y\"";
    private const string FragmentMarker = "fragmentmarker";
    private const string InvalidKeyword = "Host=fixture.invalid;Password=synthetic;" + FragmentMarker + "=y";
    private const string InvalidPort = Valid + ";Port=notNumeric";
    private const string InvalidHostPort = "Host=fixture.invalid:notNumeric;Password=synthetic";

    // Testzweck: Die API weist beide fehlerhaften Verbindungen vor dem Poolaufbau wertfrei zurück.
    [TestCase(InvalidKeyword, null)]
    [TestCase(InvalidPort, null)]
    [TestCase(Valid, InvalidKeyword)]
    [TestCase(Valid, InvalidPort)]
    [TestCase(InvalidHostPort, null)]
    [TestCase(Valid, InvalidHostPort)]
    public void Registration_ShouldRejectInvalidSettings(string runtime, string? migration)
    {
        var configuration = Configure(runtime, migration);
        var error = Assert.Catch(() => new ServiceCollection().AddFlowzerStorage(configuration));
        AssertSafe(error!);
        Assert.That(error!.Message, Does.Contain(migration == null ? "ConnectionString" : "MigrationConnectionString"));
    }

    // Testzweck: Auch direkte Migration und Statusabfrage der Readiness-Probe geben keine Parserdetails weiter.
    [TestCase(InvalidKeyword)]
    [TestCase(InvalidPort)]
    [TestCase(InvalidHostPort)]
    public void Migrator_ShouldRejectInvalidSettings(string value)
    {
        AssertSafe(Assert.CatchAsync(() => PostgreSqlMigrator.ApplyAsync(value, "flowzer"))!);
        AssertSafe(Assert.CatchAsync(() => PostgreSqlMigrator.GetStatusAsync(value, "flowzer"))!);
    }

    // Testzweck: Konfigurationsbericht und Migrationslog enthalten auch bei separater Verbindung keine Eingabewerte.
    [TestCase(InvalidKeyword)]
    [TestCase(InvalidPort)]
    [TestCase(InvalidHostPort)]
    public async Task Commands_ShouldReportOnlyTheInvalidSetting(string value)
    {
        var configuration = Configure(Valid, value);
        var logger = new CapturingLogger<PostgreSqlConnectionStringTest>();
        Assert.That(await FlowzerStorageExtensions.RunMigrationsAsync(configuration, logger), Is.EqualTo(1));
        var entry = logger.Entries.Single();
        AssertNoValues(entry.Message);
        AssertSafe(entry.Exception!);
        Assert.That(ConfigurationCheck.TryDescribeEagerOptionFailure(configuration, out var failure), Is.True);
        Assert.That(failure.Hint, Does.Contain("MigrationConnectionString"));
        AssertNoValues(failure.Hint);
    }

    // Testzweck: Gequotete Trennzeichen bleiben gültig und die Poolgrenze greift ohne Verbindungsaufbau.
    [Test]
    public void Registration_ShouldAcceptQuotedValues()
    {
        using var services = new ServiceCollection().AddFlowzerStorage(Configure(Valid, Valid)).BuildServiceProvider();
        using var source = services.GetRequiredService<NpgsqlDataSource>();
        Assert.That(new NpgsqlConnectionStringBuilder(source.ConnectionString).MaxPoolSize, Is.EqualTo(20));
    }

    private static IConfiguration Configure(string runtime, string? migration) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "PostgreSql",
            ["Storage:PostgreSql:ConnectionString"] = runtime,
            ["Storage:PostgreSql:MigrationConnectionString"] = migration
        }).Build();

    private static void AssertSafe(Exception error)
    {
        AssertNoValues(error.ToString());
        Assert.That(error.InnerException, Is.Null);
        Assert.That(error, Is.TypeOf<InvalidOperationException>());
    }

    private static void AssertNoValues(string text)
    {
        Assert.That(text, Does.Not.Contain(FragmentMarker).IgnoreCase);
        Assert.That(text, Does.Not.Contain("synthetic").And.Not.Contain("fixture.invalid")
            .And.Not.Contain("notNumeric").And.Not.Contain("x=y"));
    }
}

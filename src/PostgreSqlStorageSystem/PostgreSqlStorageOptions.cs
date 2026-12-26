using Npgsql;

namespace PostgreSqlStorageSystem;

/// <summary>
/// Konfiguration der PostgreSQL-Ablage (Abschnitt <c>Storage:PostgreSql</c>).
/// Laufzeit und Migration verwenden getrennte Identitaeten: Die Laufzeitrolle darf nur
/// lesen, einfuegen, aendern und loeschen; DDL laeuft ausschliesslich ueber die
/// Migrationsverbindung (Compose-Dienst <c>migrate</c> bzw. <c>--migrate</c>).
/// </summary>
public sealed class PostgreSqlStorageOptions
{
    public const string SectionName = "Storage:PostgreSql";
    public const string DefaultSchema = "flowzer";

    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Verbindung mit DDL-Rechten fuer Migrationen; leer = wie <see cref="ConnectionString"/>.</summary>
    public string? MigrationConnectionString { get; set; }

    public string Schema { get; set; } = DefaultSchema;

    /// <summary>
    /// Nur fuer einfache Umgebungen: Migrationen beim Start der API ausfuehren. Fuer den
    /// Produktivbetrieb ist der getrennte Migrationsschritt vorgesehen.
    /// </summary>
    public bool ApplyMigrationsOnStartup { get; set; }

    public string ResolveMigrationConnectionString() =>
        string.IsNullOrWhiteSpace(MigrationConnectionString) ? ConnectionString : MigrationConnectionString;

    public static NpgsqlConnectionStringBuilder ParseConnectionString(string connectionString, bool forMigration = false)
    {
        try
        {
            var settings = new NpgsqlConnectionStringBuilder(connectionString);
            // Manche Werte prüft Npgsql erst beim Anlegen der Datenquelle; eine Verbindung entsteht dabei nicht.
            using var probe = NpgsqlDataSource.Create(settings.ConnectionString);
            return settings;
        }
        catch (Exception)
        {
            // Auch innere Parserfehler können Teile der Verbindungszeichenfolge enthalten.
            var setting = forMigration ? nameof(MigrationConnectionString) : nameof(ConnectionString);
            throw new InvalidOperationException($"{SectionName}:{setting} is not a valid PostgreSQL connection string.");
        }
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString))
        {
            throw new InvalidOperationException("Storage:PostgreSql:ConnectionString must be set when Storage:Provider is 'PostgreSql'.");
        }

        ParseConnectionString(ConnectionString);
        if (!string.IsNullOrWhiteSpace(MigrationConnectionString))
        {
            ParseConnectionString(MigrationConnectionString, forMigration: true);
        }

        if (string.IsNullOrWhiteSpace(Schema)
            || Schema.Length > 63
            || !(char.IsAsciiLetterLower(Schema[0]) || Schema[0] == '_')
            || !Schema.All(character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_')
            || Schema.StartsWith("pg_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Storage:PostgreSql:Schema must start with a lowercase letter or underscore, consist of lowercase letters, digits or underscores, and must not start with 'pg_'.");
        }
    }
}

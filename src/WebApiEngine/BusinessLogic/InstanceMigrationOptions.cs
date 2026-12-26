using WebApiEngine.Auth;

namespace WebApiEngine.BusinessLogic;

/// <summary>Zusätzliche Sperre für den Fassungswechsel, keine Vergabe von Rechten.</summary>
public sealed class InstanceMigrationOptions
{
    public const string SectionName = "InstanceMigration";

    public string[] BlockedStartClientIds { get; set; } = [];

    public bool IsValid() =>
        BlockedStartClientIds is not null
        && BlockedStartClientIds.All(AuthorizedClientClaims.IsValidClientId)
        && BlockedStartClientIds.Distinct(StringComparer.Ordinal).Count() == BlockedStartClientIds.Length;
}

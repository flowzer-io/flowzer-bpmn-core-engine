namespace WebApiEngine.Auth;

// Keine Providerantwort oder ursprüngliche Exception an die Fehlerpipeline weiterreichen.
internal sealed class BffAuthorizationRejectedException(string error, string description)
    : Exception("Die Anmeldung wurde abgelehnt. Bitte wenden Sie sich an die Administration.")
{
    public string Error { get; } = error;
    public string Description { get; } = description;
}

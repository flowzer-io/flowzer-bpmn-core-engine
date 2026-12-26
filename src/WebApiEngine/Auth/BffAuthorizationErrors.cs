using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace WebApiEngine.Auth;

internal static class BffAuthorizationErrors
{
    private static readonly object CallbackRejection = new();

    private static BffAuthorizationRejectedException? Rejection(string error, string? description) => error switch
    {
        "invalid_redirect_uri" or "invalid_request" or "invalid_client" or "unauthorized_client"
            or "access_denied" or "unsupported_response_type" or "invalid_scope"
            or "invalid_request_object" or "invalid_request_uri" or "login_required"
            or "interaction_required" or "consent_required" or "account_selection_required"
            => new BffAuthorizationRejectedException(error, SafeDescription(description)),
        _ => null
    };

    private static string SafeDescription(string? description) => description switch
    {
        "Invalid parameter: redirect_uri" or "Invalid redirect_uri" or "Invalid redirect URI"
            or "Access denied" => description,
        _ => "redacted"
    };

    // Vor der Protokollierung durch den Handler bereinigen, aber erst nach dessen
    // State- und Korrelationsprüfung in OnRemoteFailure als Ablehnung einstufen.
    public static Task MessageReceived(MessageReceivedContext context)
    {
        var message = context.ProtocolMessage;
        if (!string.IsNullOrEmpty(message.Error))
        {
            var rejection = Rejection(message.Error, message.ErrorDescription);
            if (rejection is not null)
                context.HttpContext.Items[CallbackRejection] = rejection;
            message.Error = rejection?.Error ?? "redacted";
            message.ErrorDescription = rejection?.Description ?? "redacted";
            message.ErrorUri = null;
        }
        return Task.CompletedTask;
    }

    public static Task RemoteFailure(RemoteFailureContext context)
    {
        if (context.Failure is OpenIdConnectProtocolException
            && context.HttpContext.Items[CallbackRejection] is BffAuthorizationRejectedException rejection)
        {
            throw rejection;
        }
        return Task.CompletedTask;
    }

    private sealed record ParError(
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("error_description")] string? Description);

    // PAR läuft bereits in ChallengeAsync, nicht im RemoteFailure-Pfad. Nur am
    // PAR-Endpunkt sind HTTP-Status und strukturierte Antwort zusammen verfügbar.
    internal sealed class ParHandler(OpenIdConnectOptions options) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method != HttpMethod.Post || response.IsSuccessStatusCode)
                return response;

            var configuration = await options.ConfigurationManager!.GetConfigurationAsync(cancellationToken);
            if (!Uri.TryCreate(configuration.PushedAuthorizationRequestEndpoint, UriKind.Absolute, out var endpoint)
                || request.RequestUri != endpoint)
                return response;

            using (response)
            {
                if ((int)response.StatusCode is 400 or 401 or 403
                    && string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var body = await response.Content.ReadFromJsonAsync<ParError>(cancellationToken);
                        if (body?.Error is { } error && Rejection(error, body.Description) is { } rejection)
                            throw rejection;
                    }
                    catch (JsonException)
                    {
                        // Auch ungültige Antworten dürfen keine Rohdaten im Fehlerlog hinterlassen.
                    }
                }
                throw new HttpRequestException("Pushed authorization request failed.", null, response.StatusCode);
            }
        }
    }
}

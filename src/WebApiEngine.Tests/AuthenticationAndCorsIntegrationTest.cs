using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Model;
using StorageSystem;
using WebApiEngine.Auth;
using WebApiEngine.Controller;
using WebApiEngine.Shared;
using WebApiEngine.Ai;

namespace WebApiEngine.Tests;

/// <summary>
/// Prueft die konfigurierbare Authentifizierung (JWT Bearer / OIDC) und die CORS-Richtlinie der Web-API.
/// Die Tests ersetzen nur die OIDC-Metadatenabfrage durch einen statischen Signaturschluessel;
/// Handler, Policies und Claim-Aufloesung laufen wie in Produktion.
/// </summary>
[NonParallelizable]
public class AuthenticationAndCorsIntegrationTest
{
    private const string Issuer = "https://issuer.test/realms/flowzer";
    private const string Audience = "flowzer-api";
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("flowzer-integration-test-signing-key-with-32-bytes+"));

    // Testzweck: Mit aktiviertem JWT-Bearer-Schema sind Fachendpunkte ohne Token nicht erreichbar (401),
    // auch solche, die bisher keinen Benutzerkontext verlangten (Definitionskatalog).
    [Test]
    public async Task ProtectedEndpoints_ShouldReturnUnauthorized_WhenJwtBearerIsEnabledAndNoTokenIsSent()
    {
        await using var factory = CreateJwtFactory(new TestStorage());
        using var client = factory.CreateClient();

        var definitions = await client.GetAsync("/definition/meta");
        var userTasks = await client.GetAsync("/usertask");
        var diagnostics = await client.GetAsync("/operations/diagnostics");

        definitions.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        userTasks.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        diagnostics.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Der jobgebundene Initiatorzugang bleibt ein Worker-Endpunkt: kein
    // anonymer Zugriff, keine einfache Accessrolle und keine frei gewählte Identität im Body.
    [TestCase("anonymous", HttpStatusCode.Unauthorized)]
    [TestCase("access-only", HttpStatusCode.Forbidden)]
    [TestCase("spoofed-subject", HttpStatusCode.BadRequest)]
    [TestCase("spoofed-client", HttpStatusCode.BadRequest)]
    [TestCase("spoofed-role", HttpStatusCode.BadRequest)]
    [TestCase("empty-worker", HttpStatusCode.BadRequest)]
    [TestCase("unknown-job", HttpStatusCode.NotFound)]
    [TestCase("host-not-configured", HttpStatusCode.ServiceUnavailable)]
    public async Task JobInitiatorAccess_ShouldEnforceWorkerPolicyAndClosedRequest(string variant, HttpStatusCode expected)
    {
        await using var factory = CreateJwtFactory(new TestStorage(), requiredRole: "access",
            ticketApiClient: variant == "host-not-configured" ? "" : "tt-api");
        using var client = factory.CreateClient();
        if (variant != "anonymous")
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(claims:
            [
                new Claim("sub", Guid.NewGuid().ToString()),
                new Claim("resource_access", variant == "access-only"
                    ? """{"flowzer-api":{"roles":["access"]}}"""
                    : """{"flowzer-api":{"roles":["access","worker"]}}""", JsonClaimValueTypes.Json)
            ]));
        var body = variant == "spoofed-subject" ? """{"workerId":"worker-a","subject":"someone-else"}"""
            : variant == "spoofed-client" ? """{"workerId":"worker-a","apiClientId":"flowzer-api"}"""
            : variant == "spoofed-role" ? """{"workerId":"worker-a","requiredRole":"modeler"}"""
            : variant == "empty-worker" ? """{"workerId":""}""" : """{"workerId":"worker-a"}""";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await client.PostAsync($"/job/{Guid.NewGuid()}/initiator-access", content);
        response.StatusCode.Should().Be(expected);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("someone-else");
    }

    // Testzweck: Health-Endpunkte muessen fuer Orchestrator-Probes ohne Token erreichbar bleiben.
    [Test]
    public async Task HealthEndpoints_ShouldStayAnonymous_WhenJwtBearerIsEnabled()
    {
        await using var factory = CreateJwtFactory(new TestStorage());
        using var client = factory.CreateClient();

        var liveness = await client.GetAsync("/health");
        var readiness = await client.GetAsync("/health/ready");

        liveness.StatusCode.Should().Be(HttpStatusCode.OK);
        readiness.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // Testzweck: Ein gueltiges Token des konfigurierten Issuers oeffnet die Fachendpunkte und liefert
    // die Benutzer-Id aus dem `sub`-Claim an die User-Task-Abfrage.
    [Test]
    public async Task UserTasks_ShouldResolveUserFromSubjectClaim_WhenValidTokenIsSent()
    {
        var storage = new TestStorage();
        var userId = Guid.NewGuid();
        await using var factory = CreateJwtFactory(storage);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(userId));

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var payload = await response.Content.ReadFromJsonAsync<ApiStatusResult<ExtendedUserTaskSubscriptionDto[]>>();
        payload!.Successful.Should().BeTrue();
        storage.LastRequestedUserTaskUserId.Should().Be(userId);
    }

    // Testzweck: Entra ID liefert die Benutzer-Id im Claim `oid`, nicht in `sub`. Der Claim muss
    // unter seinem Originalnamen ankommen (kein Inbound-Claim-Mapping) und als Benutzer-Id gelten.
    [Test]
    public async Task UserTasks_ShouldResolveUserFromOidClaim_WhenSubjectIsNotAGuid()
    {
        var storage = new TestStorage();
        var userId = Guid.NewGuid();
        await using var factory = CreateJwtFactory(storage);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            CreateToken(claims: [new Claim("sub", "opaque-subject-from-entra"), new Claim("oid", userId.ToString())]));

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        storage.LastRequestedUserTaskUserId.Should().Be(userId);
    }

    // Testzweck: Nach dem Ablauf gilt ein Bearer nur noch innerhalb der Uhrentoleranz von einer Minute.
    [TestCase(-30, HttpStatusCode.OK)]
    [TestCase(-120, HttpStatusCode.Unauthorized)]
    public async Task ProtectedEndpoints_ShouldAcceptExpiredToken_OnlyWithinClockSkew(int expiresInSeconds, HttpStatusCode expected)
    {
        await using var factory = CreateJwtFactory(new TestStorage());
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(
            [new Claim("sub", Guid.NewGuid().ToString())], expires: DateTime.UtcNow.AddSeconds(expiresInSeconds)));

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(expected);
    }

    // Testzweck: Ein Token eines fremden Issuers oder mit falscher Audience wird abgelehnt.
    [Test]
    public async Task ProtectedEndpoints_ShouldReturnUnauthorized_WhenTokenIssuerOrAudienceDoesNotMatch()
    {
        await using var factory = CreateJwtFactory(new TestStorage());
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(Guid.NewGuid(), issuer: "https://someone-else.test"));
        var wrongIssuer = await client.GetAsync("/definition/meta");

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", CreateToken(Guid.NewGuid(), audience: "other-api"));
        var wrongAudience = await client.GetAsync("/definition/meta");

        wrongIssuer.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        wrongAudience.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Der technische Development-Header darf bei aktivem JWT-Bearer keinen Zugang mehr
    // verschaffen, auch nicht im Development-Environment.
    [Test]
    public async Task DevelopmentUserHeader_ShouldNotBypassAuthentication_WhenJwtBearerIsEnabled()
    {
        await using var factory = CreateJwtFactory(new TestStorage(), environmentName: "Development");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Flowzer-UserId", Guid.NewGuid().ToString());

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Eine JWT-Bearer-Konfiguration ohne Authority oder Audience ist ein Betriebsfehler und
    // muss den Host-Start abbrechen statt still ohne Schutz zu laufen.
    [Test]
    public void Host_ShouldFailToStart_WhenJwtBearerIsEnabledWithoutAuthority()
    {
        var factory = new TestWebApplicationFactory(new TestStorage(), "Production", new Dictionary<string, string?>
        {
            ["Authentication:Scheme"] = "JwtBearer",
            ["Authentication:JwtBearer:Audience"] = Audience
        });

        var action = () => factory.CreateClient();

        action.Should().Throw<Exception>().Where(exception =>
            exception.ToString().Contains("Authentication:JwtBearer:Authority", StringComparison.Ordinal));
    }

    // Testzweck: Ohne CORS-Konfiguration sendet die API ausserhalb von Development keine
    // Access-Control-Allow-Origin-Header mehr; die bisherige Wildcard galt fuer jede Umgebung.
    [Test]
    public async Task Cors_ShouldNotAllowAnyOrigin_WhenNothingIsConfiguredOutsideDevelopment()
    {
        await using var factory = new TestWebApplicationFactory(new TestStorage(), "Production");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://console.example");

        var response = await client.GetAsync("/health");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    // Testzweck: Konfigurierte Origins werden exakt zugelassen, alle anderen nicht.
    [Test]
    public async Task Cors_ShouldAllowOnlyConfiguredOrigins()
    {
        await using var factory = new TestWebApplicationFactory(new TestStorage(), "Production", new Dictionary<string, string?>
        {
            ["Cors:AllowedOrigins:0"] = "https://console.example"
        });
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Add("Origin", "https://console.example");
        var allowed = await client.GetAsync("/health");
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://evil.example");
        var denied = await client.GetAsync("/health");

        allowed.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be("https://console.example");
        denied.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();
    }

    // Testzweck: Im Development-Environment bleibt der bisherige Komfort erhalten: ohne Konfiguration
    // wird jede Origin zugelassen, damit Blazor-Dev-Server und Playwright weiter funktionieren.
    [Test]
    public async Task Cors_ShouldAllowAnyOrigin_WhenNothingIsConfiguredInDevelopment()
    {
        await using var factory = new TestWebApplicationFactory(new TestStorage(), "Development");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", "https://console.example");

        var response = await client.GetAsync("/health");

        response.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be("*");
    }

    // Testzweck: Mit konfigurierter Pflichtrolle reicht ein gueltiges Token nicht; ohne die Rolle
    // antwortet die API 403, damit selbstregistrierte Realm-Konten keinen Zugang bekommen.
    [Test]
    public async Task ProtectedEndpoints_ShouldReturnForbidden_WhenRequiredRoleIsMissing()
    {
        await using var factory = CreateJwtFactory(new TestStorage(), requiredRole: "access");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(Guid.NewGuid()));

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // Testzweck: Keycloak liefert Clientrollen unter `resource_access.<audience>.roles` als JSON-Objekt
    // im Token; genau diese Struktur muss die Pflichtrolle erfuellen, Rollen anderer Clients nicht.
    [Test]
    public async Task ProtectedEndpoints_ShouldHonorKeycloakClientRoles_WhenRequiredRoleIsConfigured()
    {
        var storage = new TestStorage();
        var userId = Guid.NewGuid();
        await using var factory = CreateJwtFactory(storage, requiredRole: "access");
        using var client = factory.CreateClient();

        var keycloakToken = CreateToken(claims:
        [
            new Claim("sub", userId.ToString()),
            new Claim("resource_access", """{"flowzer-api":{"roles":["access"]}}""", JsonClaimValueTypes.Json)
        ]);
        // Der Testtoken traegt den Claim wie Keycloak als JSON-Objekt, nicht als String.
        new JsonWebToken(keycloakToken).TryGetPayloadValue<System.Text.Json.JsonElement>("resource_access", out var resourceAccess).Should().BeTrue();
        resourceAccess.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Object);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", keycloakToken);
        var allowed = await client.GetAsync("/usertask");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(claims:
        [
            new Claim("sub", userId.ToString()),
            new Claim("resource_access", """{"other-api":{"roles":["access"]}}""", JsonClaimValueTypes.Json)
        ]));
        var otherClient = await client.GetAsync("/usertask");

        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        storage.LastRequestedUserTaskUserId.Should().Be(userId);
        otherClient.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    // Testzweck: Entra ID liefert App-Rollen im Claim `roles`; die Pflichtrolle gilt auch dort.
    [Test]
    public async Task ProtectedEndpoints_ShouldHonorEntraAppRoles_WhenRequiredRoleIsConfigured()
    {
        await using var factory = CreateJwtFactory(new TestStorage(), requiredRole: "access");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(claims:
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("roles", "reader"),
            new Claim("roles", "access")
        ]));

        var response = await client.GetAsync("/usertask");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // Testzweck: Der BFF-Modus muss unvollstaendige vertrauliche OIDC- und
    // Data-Protection-Konfigurationen beim Hoststart ablehnen statt ungeschuetzt zu starten.
    [Test]
    public void Host_ShouldFailToStart_WhenBffConfigurationIsIncomplete()
    {
        using var factory = CreateBffFactory(new TestStorage(), bffClientSecret: null);

        var action = () => factory.CreateClient();

        action.Should().Throw<Exception>().Where(exception =>
            exception.ToString().Contains("Authentication:Bff:ClientSecret", StringComparison.Ordinal));
    }

    // Testzweck: Eine BFF-Cookie-Session soll nur die minimale Benutzerprojektion ausgeben und
    // denselben GUID-Benutzerkontext wie der bestehende Bearer-Pfad verwenden.
    [Test]
    public async Task BffSession_ShouldExposeMinimalProfile_AndPreserveUserContext()
    {
        var storage = new TestStorage();
        await using var factory = CreateBffFactory(storage);
        using var client = CreateSecureCookieClient(factory);
        var userId = Guid.NewGuid();

        var signIn = await client.GetAsync($"/__tests/bff/signin?userId={userId}");
        var session = await client.GetAsync("/bff/session");
        var tasks = await client.GetAsync("/usertask");
        var json = await session.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();

        signIn.StatusCode.Should().Be(HttpStatusCode.NoContent);
        signIn.Headers.GetValues("Set-Cookie").Should().ContainSingle(value =>
            value.StartsWith("__Host-Flowzer-Session=", StringComparison.Ordinal)
            && value.Contains("path=/", StringComparison.OrdinalIgnoreCase)
            && value.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && value.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && value.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("domain=", StringComparison.OrdinalIgnoreCase));
        session.StatusCode.Should().Be(HttpStatusCode.OK);
        session.Headers.CacheControl!.NoStore.Should().BeTrue();
        json.GetProperty("id").GetString().Should().Be(userId.ToString());
        json.GetProperty("name").GetString().Should().Be("Ada Lovelace");
        json.GetProperty("email").GetString().Should().Be("ada@example.test");
        json.GetProperty("capabilities").EnumerateArray().Select(value => value.GetString())
            .Should().BeEquivalentTo(
                "access", "modeler", "operator", "worker", "aiConnectionUse", "aiConnectionManage");
        json.TryGetProperty("accessToken", out _).Should().BeFalse();
        json.TryGetProperty("refreshToken", out _).Should().BeFalse();
        tasks.StatusCode.Should().Be(HttpStatusCode.OK);
        storage.LastRequestedUserTaskUserId.Should().Be(userId);
    }

    // Testzweck: Cookie-authentifizierte Schreibzugriffe muessen vor der Controller-Ausfuehrung
    // sowohl einen gueltigen Origin als auch ein Antiforgery-Token nachweisen.
    [Test]
    public async Task BffCookieMutation_ShouldRequireSameOriginAndCsrfToken()
    {
        await using var factory = CreateBffFactory(new TestStorage());
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");

        var missingEverything = await client.PostAsync("/__tests/bff/mutate", null);
        using var csrfResponse = await client.GetAsync("/bff/csrf");
        var csrf = await csrfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        csrfResponse.Headers.GetValues("Set-Cookie").Should().ContainSingle(value =>
            value.StartsWith("__Host-Flowzer-Csrf=", StringComparison.Ordinal)
            && value.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && value.Contains("httponly", StringComparison.OrdinalIgnoreCase)
            && value.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase)
            && !value.Contains("domain=", StringComparison.OrdinalIgnoreCase));
        var headerName = csrf.GetProperty("headerName").GetString()!;
        var requestToken = csrf.GetProperty("requestToken").GetString()!;

        using var missingTokenRequest = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        missingTokenRequest.Headers.Add("Origin", "https://localhost");
        var missingToken = await client.SendAsync(missingTokenRequest);
        using var invalidTokenRequest = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        invalidTokenRequest.Headers.Add("Origin", "https://localhost");
        invalidTokenRequest.Headers.Add(headerName, "not-an-antiforgery-token");
        var invalidToken = await client.SendAsync(invalidTokenRequest);

        using var foreignOriginRequest = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        foreignOriginRequest.Headers.Add(headerName, requestToken);
        foreignOriginRequest.Headers.Add("Origin", "https://evil.example");
        var foreignOrigin = await client.SendAsync(foreignOriginRequest);

        using var validRequest = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        validRequest.Headers.Add(headerName, requestToken);
        validRequest.Headers.Add("Origin", "https://localhost");
        var valid = await client.SendAsync(validRequest);

        missingEverything.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingEverything.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        foreignOrigin.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        missingToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        invalidToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        valid.StatusCode.Should().Be(HttpStatusCode.NoContent);
        factory.Services.GetRequiredService<BffMutationProbe>().Executions.Should().Be(1);
    }

    // Testzweck: Externe Bearer-Clients bleiben im BFF-Modus CSRF-frei kompatibel; ein absichtlich
    // gesendeter ungueltiger Bearer-Header darf dagegen nicht auf ein vorhandenes Cookie fallen.
    [Test]
    public async Task BffMutation_ShouldKeepBearerCompatibility_WithoutCookieFallback()
    {
        await using var factory = CreateBffFactory(new TestStorage());
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");

        using var validBearer = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        validBearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(claims:
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("resource_access", """{"flowzer-api":{"roles":["access"]}}""", JsonClaimValueTypes.Json)
        ]));
        var allowed = await client.SendAsync(validBearer);

        using var invalidBearer = new HttpRequestMessage(HttpMethod.Post, "/__tests/bff/mutate");
        invalidBearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-token");
        var denied = await client.SendAsync(invalidBearer);

        allowed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        denied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        factory.Services.GetRequiredService<BffMutationProbe>().Executions.Should().Be(1);
    }

    // Testzweck: Login-Ruecksprungziele muessen serverseitig auf lokale Pfade begrenzt sein und
    // Logout darf die Cookie-Session nur mit gueltigem CSRF-Nachweis beenden.
    [Test]
    public async Task BffLoginAndLogout_ShouldRejectOpenRedirects_AndProtectSignOut()
    {
        await using var factory = CreateBffFactory(new TestStorage());
        using var client = CreateSecureCookieClient(factory);

        var invalidAbsolute = await client.GetAsync("/bff/login?returnTo=https%3A%2F%2Fevil.example");
        var invalidProtocolRelative = await client.GetAsync("/bff/login?returnTo=%2F%2Fevil.example");
        var validLocal = await client.GetAsync("/bff/login?returnTo=%2Ftasks%3Ftask%3D42");
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");
        var logoutWithoutCsrf = await client.PostAsync("/bff/logout", null);

        using var csrfResponse = await client.GetAsync("/bff/csrf");
        var csrf = await csrfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/bff/logout");
        logoutRequest.Headers.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("requestToken").GetString()!);
        logoutRequest.Headers.Add("Origin", "https://localhost");
        var logout = await client.SendAsync(logoutRequest);
        var sessionAfterLogout = await client.GetAsync("/bff/session");

        invalidAbsolute.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        invalidProtocolRelative.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        validLocal.StatusCode.Should().Be(HttpStatusCode.Redirect);
        validLocal.Headers.Location!.ToString().Should().StartWith($"{Issuer}/protocol/openid-connect/auth");
        logoutWithoutCsrf.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        logout.StatusCode.Should().Be(HttpStatusCode.NoContent);
        sessionAfterLogout.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Ein gueltig angemeldetes Konto ohne Freischaltung muss seine minimale Sitzung
    // sehen und CSRF-geschuetzt abmelden koennen, ohne dadurch Fachzugriff zu erhalten.
    [Test]
    public async Task BffSessionWithoutAccessRole_ShouldAllowSessionManagementButDenyBusinessAccess()
    {
        await using var factory = CreateBffFactory(new TestStorage());
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}&hasAccess=false");

        var session = await client.GetAsync("/bff/session");
        session.StatusCode.Should().Be(HttpStatusCode.OK);
        var profile = await session.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        profile.GetProperty("capabilities").GetArrayLength().Should().Be(0);
        (await client.GetAsync("/definition/meta")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var csrfResponse = await client.GetAsync("/bff/csrf");
        csrfResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var csrf = await csrfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/bff/logout");
        logoutRequest.Headers.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("requestToken").GetString()!);
        logoutRequest.Headers.Add("Origin", "https://localhost");
        (await client.SendAsync(logoutRequest)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/bff/session")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Ohne den Schalter ProviderLogout bleibt die Abmeldung lokal: Der echte
    // Code-Flow legt kein ID-Token im serverseitigen Ticket ab und POST /bff/logout antwortet 204.
    [Test]
    public async Task BffLogout_ShouldStayLocal_WhenProviderLogoutIsDisabled()
    {
        var tokenEndpoint = new OidcTokenEndpointStub();
        await using var factory = CreateBffFactory(
            new TestStorage(),
            configureTestServices: services => UseOidcBackchannel(services, tokenEndpoint));
        using var client = CreateSecureCookieClient(factory);

        var signIn = await SignInThroughOidcAsync(client, tokenEndpoint, Guid.NewGuid());
        var storedTicket = await RetrieveStoredTicketAsync(factory, signIn.SessionCookie);
        var logout = await LogoutWithCsrfAsync(client);

        storedTicket.Properties.GetTokenValue("refresh_token").Should().Be(OidcTokenEndpointStub.RefreshToken);
        storedTicket.Properties.GetTokenValue("id_token").Should().BeNull();
        logout.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await logout.Content.ReadAsStringAsync()).Should().BeEmpty();
        (await client.GetAsync("/bff/session")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Mit ProviderLogout legt der echte Code-Flow das ID-Token nur im serverseitigen
    // Ticket ab (nicht im Cookie, in keiner Antwort) und POST /bff/logout liefert 200 mit der
    // korrekt kodierten Abmeldeadresse des Providers samt id_token_hint und client_id.
    [Test]
    public async Task BffLogout_ShouldReturnProviderLogoutUrl_AndKeepIdTokenServerSide()
    {
        var tokenEndpoint = new OidcTokenEndpointStub();
        await using var factory = CreateBffFactory(
            new TestStorage(),
            providerLogout: true,
            configureTestServices: services => UseOidcBackchannel(services, tokenEndpoint));
        using var client = CreateSecureCookieClient(factory);

        var signIn = await SignInThroughOidcAsync(client, tokenEndpoint, Guid.NewGuid());
        var storedTicket = await RetrieveStoredTicketAsync(factory, signIn.SessionCookie);
        var session = await client.GetAsync("/bff/session");
        var csrf = await client.GetAsync("/bff/csrf");
        var logout = await LogoutWithCsrfAsync(client);
        var sessionAfterLogout = await client.GetAsync("/bff/session");

        // Serverseitig: das ID-Token liegt neben dem Refresh-Token im Ticket.
        storedTicket.Properties.GetTokenValue("id_token").Should().Be(signIn.IdToken);
        storedTicket.Properties.GetTokenValue("refresh_token").Should().Be(OidcTokenEndpointStub.RefreshToken);

        // Browserseitig: das Cookie traegt nur den Sitzungsschluessel, keine Tokens.
        var cookieTicket = UnprotectSessionCookie(factory, signIn.SessionCookie);
        cookieTicket.Properties.GetTokens().Should().BeEmpty();
        cookieTicket.Principal.Claims.Should().ContainSingle();
        signIn.SessionCookie.Should().NotContain(signIn.IdToken);
        foreach (var response in new[] { signIn.Callback, session, csrf, logout, sessionAfterLogout })
        {
            var setCookies = response.Headers.TryGetValues("Set-Cookie", out var values) ? values : [];
            setCookies.Should().NotContain(value => value.Contains(signIn.IdToken, StringComparison.Ordinal));
        }

        foreach (var response in new[] { signIn.Callback, session, csrf, sessionAfterLogout })
        {
            (await response.Content.ReadAsStringAsync()).Should().NotContain(signIn.IdToken);
        }

        session.StatusCode.Should().Be(HttpStatusCode.OK);
        logout.StatusCode.Should().Be(HttpStatusCode.OK);
        logout.Headers.CacheControl!.NoStore.Should().BeTrue();
        var body = await logout.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        body.EnumerateObject().Select(property => property.Name).Should().Equal("redirectTo");
        var redirectTo = body.GetProperty("redirectTo").GetString()!;
        var endSession = new Uri(redirectTo);
        endSession.GetLeftPart(UriPartial.Path).Should().Be($"{Issuer}/protocol/openid-connect/logout");
        var parameters = QueryHelpers.ParseQuery(endSession.Query);
        parameters.Keys.Should().BeEquivalentTo("id_token_hint", "post_logout_redirect_uri", "client_id");
        parameters["id_token_hint"].ToString().Should().Be(signIn.IdToken);
        parameters["post_logout_redirect_uri"].ToString().Should().Be("https://localhost/");
        parameters["client_id"].ToString().Should().Be("flowzer-console");
        redirectTo.Should().Contain("post_logout_redirect_uri=https%3A%2F%2Flocalhost%2F");
        sessionAfterLogout.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Eine Sitzung ohne gespeichertes ID-Token (etwa von vor dem Update) erhaelt mit
    // ProviderLogout trotzdem die Abmeldeadresse, dann ohne id_token_hint, aber mit client_id und
    // dem konfigurierten Ruecksprungpfad.
    [Test]
    public async Task BffLogout_ShouldOmitIdTokenHint_WhenTheSessionHasNoIdToken()
    {
        await using var factory = CreateBffFactory(
            new TestStorage(),
            providerLogout: true,
            postLogoutPath: "/abgemeldet?grund=logout");
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");

        var logout = await LogoutWithCsrfAsync(client);

        logout.StatusCode.Should().Be(HttpStatusCode.OK);
        var redirectTo = (await logout.Content.ReadFromJsonAsync<BffLogoutResponseDto>())!.RedirectTo;
        var parameters = QueryHelpers.ParseQuery(new Uri(redirectTo).Query);
        parameters.Keys.Should().BeEquivalentTo("post_logout_redirect_uri", "client_id");
        parameters["post_logout_redirect_uri"].ToString().Should().Be("https://localhost/abgemeldet?grund=logout");
        parameters["client_id"].ToString().Should().Be("flowzer-console");
        (await client.GetAsync("/bff/session")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Nennt die Discovery keinen end_session_endpoint, bleibt es trotz Schalter bei
    // der lokalen Abmeldung mit 204.
    [Test]
    public async Task BffLogout_ShouldReturnNoContent_WhenDiscoveryHasNoEndSessionEndpoint()
    {
        await using var factory = CreateBffFactory(
            new TestStorage(),
            providerLogout: true,
            configureTestServices: services => UseOidcConfiguration(services, new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration
                {
                    Issuer = Issuer,
                    AuthorizationEndpoint = $"{Issuer}/protocol/openid-connect/auth",
                    TokenEndpoint = $"{Issuer}/protocol/openid-connect/token",
                    SigningKeys = { SigningKey }
                })));
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");

        var logout = await LogoutWithCsrfAsync(client);

        logout.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/bff/session")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // Testzweck: Sind die OIDC-Metadaten nicht ladbar, ist die lokale Sitzung trotzdem beendet
    // (204); die Warnung nennt nur den Ausnahmetyp, keine Meldung der Metadatenabfrage.
    [Test]
    public async Task BffLogout_ShouldEndLocalSession_WhenDiscoveryIsUnavailable()
    {
        var logger = new CapturingLogger<BffController>();
        await using var factory = CreateBffFactory(
            new TestStorage(),
            providerLogout: true,
            configureTestServices: services =>
            {
                UseOidcConfiguration(services, new UnavailableConfigurationManager());
                services.AddSingleton<ILogger<BffController>>(logger);
            });
        using var client = CreateSecureCookieClient(factory);
        await client.GetAsync($"/__tests/bff/signin?userId={Guid.NewGuid()}");

        var logout = await LogoutWithCsrfAsync(client);

        logout.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetAsync("/bff/session")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().Contain(nameof(InvalidOperationException))
            .And.NotContain(UnavailableConfigurationManager.Detail);
    }

    // Testzweck: Ohne BFF muss der explizit anonyme Login-Endpunkt 404 statt eines DI-Fehlers
    // liefern; die optionale Antiforgery-Registrierung darf den Bearer-Betrieb nicht brechen.
    [Test]
    public async Task BffLogin_ShouldReturnNotFound_WhenOnlyBearerIsEnabled()
    {
        await using var factory = CreateJwtFactory(new TestStorage());
        using var client = factory.CreateClient();

        (await client.GetAsync("/bff/login")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Testzweck: Verwenden und Verwalten von KI-Verbindungen sind getrennte, fail-closed
    // Rollen; ein reiner Verwender darf lesen, aber keine Secret-Referenz schreiben. Der
    // Legacy-Schalter fuer leere Rollennamen ist bewusst gesetzt, damit die Tokens nur die
    // KI-Rolle tragen; zugleich belegt der Fall, dass die KI-Rollen auch dann gesperrt bleiben.
    [Test]
    public async Task AiConnectionPolicies_ShouldSeparateUseAndManagementRoles()
    {
        var storage = new TestStorage();
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Scheme"] = "JwtBearer",
            ["Authentication:JwtBearer:Authority"] = Issuer,
            ["Authentication:JwtBearer:Audience"] = Audience,
            ["Authentication:JwtBearer:Roles:AiConnectionUser"] = "ai-user",
            ["Authentication:JwtBearer:Roles:AiConnectionManager"] = "ai-manager",
            ["Authentication:JwtBearer:LegacyPermissiveRoles"] = "true",
            ["Ai:AllowCloudProviders"] = "true"
        };
        await using var factory = new TestWebApplicationFactory(
            storage, "Production", settings, useStaticSigningKey: true);
        using var client = factory.CreateClient();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken([new Claim("sub", Guid.NewGuid().ToString())]));
        (await client.GetAsync("/ai/connection")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.GetAsync("/ai/tool")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken([
                new Claim("sub", Guid.NewGuid().ToString()),
                new Claim("roles", "ai-user")
            ]));
        (await client.GetAsync("/ai/connection")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/ai/tool")).StatusCode.Should().Be(HttpStatusCode.OK);
        var deniedWrite = await client.PostAsJsonAsync("/ai/connection", new CreateAiConnectionRequestDto
        {
            Name = "Nicht erlaubt",
            Provider = AiProviderKindDto.OpenAi,
            Location = AiProcessingLocationDto.Cloud,
            DefaultModel = "gpt-example",
            SecretReference = "env:FLOWZER_AI_OPENAI"
        });
        deniedWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken([
                new Claim("sub", Guid.NewGuid().ToString()),
                new Claim("roles", "ai-manager")
            ]));
        (await client.GetAsync("/ai/connection")).StatusCode.Should().Be(HttpStatusCode.OK);
        var allowedWrite = await client.PostAsJsonAsync("/ai/connection", new CreateAiConnectionRequestDto
        {
            Name = "Administriert",
            Provider = AiProviderKindDto.OpenAi,
            Location = AiProcessingLocationDto.Cloud,
            DefaultModel = "gpt-example",
            SecretReference = "env:FLOWZER_AI_OPENAI"
        });
        allowedWrite.StatusCode.Should().Be(HttpStatusCode.Created);
        var createdBody = await allowedWrite.Content.ReadAsStringAsync();
        createdBody.Should().NotContain("secretReference");
        createdBody.Should().NotContain("FLOWZER_AI_OPENAI");
        using var createdJson = System.Text.Json.JsonDocument.Parse(createdBody);
        var created = createdJson.RootElement.GetProperty("result");
        var createdId = created.GetProperty("id").GetGuid();
        var createdRevision = created.GetProperty("revision").GetInt64();
        var disabled = await client.PutAsJsonAsync($"/ai/connection/{createdId}/enabled", new SetAiConnectionEnabledRequestDto
        {
            ExpectedRevision = createdRevision,
            Enabled = false
        });
        disabled.StatusCode.Should().Be(HttpStatusCode.OK);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", CreateToken([
                new Claim("sub", Guid.NewGuid().ToString()),
                new Claim("roles", "ai-user")
            ]));
        var useOnlyList = (await (await client.GetAsync("/ai/connection"))
            .Content.ReadFromJsonAsync<ApiStatusResult<AiConnectionDto[]>>())!.Result!;
        useOnlyList.Should().BeEmpty();
        (await client.GetAsync($"/ai/connection/{createdId}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // Testzweck: Die optionale BFF-Fassade muss auch im offenen Entwicklungsmodus abgeschaltet
    // bleiben, statt Authentifizierung ohne registriertes Schema anzufordern.
    [TestCase("login", "GET")]
    [TestCase("session", "GET")]
    [TestCase("csrf", "GET")]
    [TestCase("logout", "POST")]
    public async Task BffEndpoints_ShouldReturnNotFound_WhenAuthenticationIsDisabled(string endpoint, string method)
    {
        await using var factory = new TestWebApplicationFactory(new TestStorage(), "Development");
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), $"/bff/{endpoint}");

        (await client.SendAsync(request)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static TestWebApplicationFactory CreateJwtFactory(TestStorage storage, string environmentName = "Production",
        string? requiredRole = null, string ticketApiClient = "")
    {
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Scheme"] = "JwtBearer",
            ["Authentication:JwtBearer:Authority"] = Issuer,
            ["Authentication:JwtBearer:Audience"] = Audience,
            ["Authentication:JwtBearer:Roles:Modeler"] = "modeler",
            ["Authentication:JwtBearer:Roles:Operator"] = "operator",
            ["Authentication:JwtBearer:Roles:Worker"] = "worker"
        };
        settings["TickyTaskTicketActions:ApiClientId"] = ticketApiClient;
        if (requiredRole is not null)
        {
            settings["Authentication:JwtBearer:RequiredRole"] = requiredRole;
        }
        else
        {
            // Ohne Zugangsrolle pruefen die Faelle die reine Anmeldung ("jede angemeldete
            // Person"). Das ist nur noch als ausdrueckliche Legacy-Wahl zulaessig.
            settings["Authentication:JwtBearer:LegacyPermissiveRoles"] = "true";
        }

        return new TestWebApplicationFactory(storage, environmentName, settings, useStaticSigningKey: true);
    }

    // Testzweck: Nur HTML-Navigation erhält bei PAR-Ablehnung ein festes Ziel ohne returnTo oder Providerwerte.
    [TestCase(400, "invalid_request", 302, "text/html,application/xhtml+xml,*/*;q=0.8")]
    [TestCase(400, "invalid_request", 302, "text/html", "navigate")]
    [TestCase(400, "invalid_request", 502, "text/html", "cors")]
    [TestCase(400, "invalid_request", 502, "text/html", "same-origin")]
    [TestCase(400, "invalid_request", 502, "application/json", "navigate")]
    [TestCase(400, "invalid_request", 502, "application/json")]
    [TestCase(400, "invalid_request", 502, "*/*")]
    [TestCase(400, "invalid_request", 502, "text/html;q=0,application/json")]
    [TestCase(503, "invalid_request", 500, "text/html")]
    [TestCase(400, "invalid_redirect_uri", 502)]
    [TestCase(400, "invalid_request", 502)]
    [TestCase(400, "unsafe-marker", 500)]
    [TestCase(400, "server_error", 500)]
    [TestCase(503, "invalid_redirect_uri", 500)]
    [TestCase(0, "", 500)]
    public async Task BffLogin_ParFailure(int status, string error, int expected,
        string? accept = null, string? fetchMode = null)
    {
        var logger = new CapturingLogger<BffController>();
        await using var factory = CreateBffFactory(new TestStorage(), configureTestServices: services =>
        {
            services.AddSingleton<ILogger<BffController>>(logger);
            services.Configure<OpenIdConnectOptions>(FlowzerAuthenticationSchemes.OpenIdConnect,
                options => options.BackchannelHttpHandler = new ParStub(status, error));
            UseOidcConfiguration(services, new StaticConfigurationManager<OpenIdConnectConfiguration>(
                new OpenIdConnectConfiguration
                {
                    Issuer = Issuer,
                    AuthorizationEndpoint = $"{Issuer}/auth",
                    PushedAuthorizationRequestEndpoint = $"{Issuer}/par"
                }));
        });
        using var client = CreateSecureCookieClient(factory);
        if (accept is not null) client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        if (fetchMode is not null) client.DefaultRequestHeaders.Add("Sec-Fetch-Mode", fetchMode);
        var response = await client.GetAsync("/bff/login?returnTo=/unsafe-marker");
        ((int)response.StatusCode).Should().Be(expected);
        if (expected == 302)
            response.Headers.Location!.OriginalString.Should().Be("/?signin=rejected");
        else if (expected == 502)
            await AssertRejection(response, logger, error, error == "invalid_request" ? "redacted" : "Invalid parameter: redirect_uri");
        else
            logger.Entries.Should().BeEmpty();
    }

    // Testzweck: Erst nach gültiger Korrelation darf der Callback zur Anmeldung führen, für APIs bleibt es bei JSON.
    [TestCase(true, "invalid_request", 302, "text/html")]
    [TestCase(true, "access_denied", 302, "text/html")]
    [TestCase(true, "login_required", 302, "text/html")]
    [TestCase(true, "interaction_required", 302, "text/html")]
    [TestCase(true, "consent_required", 302, "text/html")]
    [TestCase(true, "account_selection_required", 302, "text/html")]
    [TestCase(false, "access_denied", 500, "text/html")]
    [TestCase(true, "access_denied", 502)]
    [TestCase(false, "access_denied", 500)]
    [TestCase(true, "temporarily_unavailable", 500)]
    public async Task BffLogin_CallbackFailure(bool validState, string error, int expected, string? accept = null)
    {
        var logger = new CapturingLogger<BffController>();
        await using var factory = CreateBffFactory(new TestStorage(), configureTestServices: services =>
            services.AddSingleton<ILogger<BffController>>(logger));
        using var client = CreateSecureCookieClient(factory);
        var challenge = await client.GetAsync("/bff/login");
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["state"] = validState ? state : "invalid",
            ["error"] = error,
            ["error_description"] = "Invalid parameter: redirect_uri\r\nunsafe-marker" + new string('x', 500),
            ["error_uri"] = "https://example.invalid/unsafe-marker"
        });
        if (accept is not null) client.DefaultRequestHeaders.Accept.ParseAdd(accept);
        var response = await client.PostAsync("/bff/signin-oidc", form);
        ((int)response.StatusCode).Should().Be(expected);
        if (expected == 302)
            response.Headers.Location!.OriginalString.Should().Be(
                error switch
                {
                    "access_denied" => "/?signin=denied",
                    "invalid_request" => "/?signin=rejected",
                    _ => "/?signin=retry"
                });
        else if (expected == 502)
            await AssertRejection(response, logger, error, "redacted");
        else
            logger.Entries.Should().BeEmpty();
    }

    private static async Task AssertRejection(HttpResponseMessage response,
        CapturingLogger<BffController> logger, string error, string description)
    {
        response.Headers.Location.Should().BeNull();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain(error).And.NotContain("unsafe-marker").And.NotContain("redirect_uri");
        using var json = System.Text.Json.JsonDocument.Parse(body);
        json.RootElement.GetProperty("code").GetString().Should().Be("bff.authorization-rejected");
        json.RootElement.GetProperty("status").GetInt32().Should().Be(502);
        var entry = logger.Entries.Should().ContainSingle().Which;
        entry.Exception.Should().BeNull();
        entry.Message.Should().Contain($"error={error}").And.Contain($"error_description={description}")
            .And.NotContain("unsafe-marker").And.NotContain("\r").And.NotContain("\n");
        entry.Message.Length.Should().BeLessThan(200);
    }

    private sealed class ParStub(int status, string error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri!.AbsoluteUri.Should().Be($"{Issuer}/par");
            if (status == 0) throw new HttpRequestException("offline");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = JsonContent.Create(new
                {
                    error,
                    error_description = error == "invalid_request" ? "unsafe-marker\r\nunsafe-marker" : "Invalid parameter: redirect_uri",
                    extra = "unsafe-marker"
                })
            });
        }
    }

    private static TestWebApplicationFactory CreateBffFactory(
        TestStorage storage,
        string? bffClientSecret = "test-client-secret",
        bool providerLogout = false,
        string? postLogoutPath = null,
        Action<IServiceCollection>? configureTestServices = null)
    {
        var dataProtectionPath = Path.Combine(Path.GetTempPath(), $"flowzer-bff-keys-{Guid.NewGuid():N}");
        var settings = new Dictionary<string, string?>
        {
            ["Authentication:Scheme"] = "Bff",
            ["Authentication:JwtBearer:Authority"] = Issuer,
            ["Authentication:JwtBearer:Audience"] = Audience,
            ["Authentication:JwtBearer:RequiredRole"] = "access",
            ["Authentication:JwtBearer:Roles:Modeler"] = "modeler",
            ["Authentication:JwtBearer:Roles:Operator"] = "operator",
            ["Authentication:JwtBearer:Roles:Worker"] = "worker",
            ["Authentication:JwtBearer:Roles:AiConnectionUser"] = "ai-user",
            ["Authentication:JwtBearer:Roles:AiConnectionManager"] = "ai-manager",
            ["Authentication:Bff:ClientId"] = "flowzer-console",
            ["Authentication:Bff:ClientSecret"] = bffClientSecret,
            ["Authentication:Bff:DataProtectionKeysPath"] = dataProtectionPath
        };
        if (providerLogout)
        {
            settings["Authentication:Bff:ProviderLogout"] = "true";
        }

        if (postLogoutPath is not null)
        {
            settings["Authentication:Bff:PostLogoutPath"] = postLogoutPath;
        }

        return new TestWebApplicationFactory(
            storage,
            "Production",
            settings,
            useStaticSigningKey: true,
            enableBffTestEndpoints: true,
            temporaryDataProtectionPath: dataProtectionPath,
            configureTestServices: configureTestServices);
    }

    /// <summary>
    /// Fuehrt den echten Code-Flow des OIDC-Handlers aus: Challenge, Rueckruf per form_post,
    /// Code-Tausch, ID-Token- und Nonce-Pruefung, Access-Token-Pruefung und Cookie-Anmeldung.
    /// Ersetzt sind nur die Anmeldeseite des Providers (der Test liest state und nonce aus der
    /// Weiterleitung) und sein Token-Endpunkt (Backchannel-Stub).
    /// </summary>
    private static async Task<OidcSignIn> SignInThroughOidcAsync(HttpClient client, OidcTokenEndpointStub tokenEndpoint, Guid userId)
    {
        var challenge = await client.GetAsync("/bff/login?returnTo=%2F");
        challenge.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var authorization = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);

        var idToken = CreateToken(
            [
                new Claim("sub", userId.ToString()),
                new Claim("nonce", authorization["nonce"].ToString()),
                new Claim("name", "Ada Lovelace")
            ],
            audience: "flowzer-console");
        var accessToken = CreateToken(
        [
            new Claim("sub", userId.ToString()),
            new Claim("resource_access", """{"flowzer-api":{"roles":["access"]}}""", JsonClaimValueTypes.Json)
        ]);
        tokenEndpoint.Respond(accessToken, idToken);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "test-authorization-code",
            ["state"] = authorization["state"].ToString()
        });
        var callback = await client.PostAsync("/bff/signin-oidc", form);
        callback.StatusCode.Should().Be(HttpStatusCode.Redirect);
        callback.Headers.Location!.ToString().Should().Be("/");
        tokenEndpoint.Requests.Should().Be(1);

        var sessionCookie = callback.Headers.GetValues("Set-Cookie")
            .Single(value => value.StartsWith("__Host-Flowzer-Session=", StringComparison.Ordinal));
        var cookieValue = sessionCookie["__Host-Flowzer-Session=".Length..].Split(';')[0];
        return new OidcSignIn(idToken, cookieValue, callback);
    }

    private static AuthenticationTicket UnprotectSessionCookie(TestWebApplicationFactory factory, string cookieValue)
    {
        var cookieOptions = factory.Services
            .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(FlowzerAuthenticationSchemes.Cookie);
        var ticket = cookieOptions.TicketDataFormat.Unprotect(cookieValue);
        ticket.Should().NotBeNull("das Sitzungscookie muss mit dem Schluesselring der API lesbar sein");
        return ticket!;
    }

    private static async Task<AuthenticationTicket> RetrieveStoredTicketAsync(TestWebApplicationFactory factory, string cookieValue)
    {
        var sessionKey = UnprotectSessionCookie(factory, cookieValue).Principal.Claims.Single().Value;
        var ticket = await factory.Services.GetRequiredService<BffSessionStore>().RetrieveAsync(sessionKey);
        ticket.Should().NotBeNull("der Sitzungsschluessel verweist auf das serverseitige Ticket");
        return ticket!;
    }

    private static async Task<HttpResponseMessage> LogoutWithCsrfAsync(HttpClient client)
    {
        using var csrfResponse = await client.GetAsync("/bff/csrf");
        csrfResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var csrf = await csrfResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        using var logoutRequest = new HttpRequestMessage(HttpMethod.Post, "/bff/logout");
        logoutRequest.Headers.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("requestToken").GetString()!);
        logoutRequest.Headers.Add("Origin", "https://localhost");
        return await client.SendAsync(logoutRequest);
    }

    private static void UseOidcBackchannel(IServiceCollection services, OidcTokenEndpointStub tokenEndpoint) =>
        services.PostConfigure<OpenIdConnectOptions>(
            FlowzerAuthenticationSchemes.OpenIdConnect,
            options => options.Backchannel = new HttpClient(tokenEndpoint));

    private static void UseOidcConfiguration(
        IServiceCollection services,
        IConfigurationManager<OpenIdConnectConfiguration> configurationManager) =>
        services.PostConfigure<OpenIdConnectOptions>(
            FlowzerAuthenticationSchemes.OpenIdConnect,
            options => options.ConfigurationManager = configurationManager);

    private sealed record OidcSignIn(string IdToken, string SessionCookie, HttpResponseMessage Callback);

    /// <summary>Token-Endpunkt des Providers im Test: beantwortet ausschliesslich den Code-Tausch.</summary>
    private sealed class OidcTokenEndpointStub : HttpMessageHandler
    {
        public const string RefreshToken = "test-refresh-token";
        private string? _response;

        public int Requests { get; private set; }

        public void Respond(string accessToken, string idToken) =>
            _response = System.Text.Json.JsonSerializer.Serialize(new
            {
                access_token = accessToken,
                id_token = idToken,
                refresh_token = RefreshToken,
                token_type = "Bearer",
                expires_in = 300
            });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Method.Should().Be(HttpMethod.Post);
            request.RequestUri!.AbsoluteUri.Should().Be($"{Issuer}/protocol/openid-connect/token");
            (await request.Content!.ReadAsStringAsync(cancellationToken)).Should().Contain("grant_type=authorization_code");
            Requests++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_response ?? throw new InvalidOperationException("No token response prepared."), Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>Discovery nicht erreichbar; die Meldung darf nicht im Log landen.</summary>
    private sealed class UnavailableConfigurationManager : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public const string Detail = "metadata-detail-that-must-not-be-logged";

        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(CancellationToken cancel) =>
            Task.FromException<OpenIdConnectConfiguration>(new InvalidOperationException(Detail));

        public void RequestRefresh()
        {
        }
    }

    private static HttpClient CreateSecureCookieClient(TestWebApplicationFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
            BaseAddress = new Uri("https://localhost")
        });

    private static string CreateToken(Guid userId, string issuer = Issuer, string audience = Audience)
    {
        return CreateToken([new Claim("sub", userId.ToString())], issuer, audience);
    }

    private static string CreateToken(
        Claim[] claims, string issuer = Issuer, string audience = Audience, DateTime? expires = null)
    {
        var handler = new JsonWebTokenHandler();
        return handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            // Fester Beginn, damit auch abgelaufene Token einen gueltigen Zeitraum haben.
            NotBefore = DateTime.UtcNow.AddMinutes(-10),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256),
            Subject = new ClaimsIdentity(claims)
        });
    }

    private sealed class TestWebApplicationFactory(
        TestStorage storage,
        string environmentName,
        IReadOnlyDictionary<string, string?>? configuration = null,
        bool useStaticSigningKey = false,
        bool enableBffTestEndpoints = false,
        string? temporaryDataProtectionPath = null,
        Action<IServiceCollection>? configureTestServices = null) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting(WebHostDefaults.EnvironmentKey, environmentName);

            // Auth und CORS werden in Program.cs zur Registrierungszeit aus builder.Configuration
            // gelesen. Werte aus ConfigureAppConfiguration sind dort noch nicht sichtbar, Host-Settings
            // (UseSetting) dagegen schon.
            builder.UseSetting("TimerScheduler:Enabled", "false");
            foreach (var entry in configuration ?? new Dictionary<string, string?>())
            {
                builder.UseSetting(entry.Key, entry.Value);
            }

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IStorageSystem>();
                services.RemoveAll<ITransactionalStorageProvider>();
                services.AddSingleton<IStorageSystem>(storage);
                services.AddSingleton<ITransactionalStorageProvider>(new TestTransactionalStorageProvider(storage));

                if (enableBffTestEndpoints)
                {
                    services.AddSingleton<BffMutationProbe>();
                    services.AddControllers().AddApplicationPart(typeof(BffTestController).Assembly);
                }

                if (useStaticSigningKey)
                {
                    // Ersetzt ausschliesslich die OIDC-Discovery (Netzwerkzugriff auf die Authority)
                    // durch statische Metadaten mit dem Testschluessel. Alles andere bleibt produktiv.
                    services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    {
                        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                            new OpenIdConnectConfiguration
                            {
                                Issuer = Issuer,
                                SigningKeys = { SigningKey }
                            });
                    });

                    if (enableBffTestEndpoints)
                    {
                        services.PostConfigure<OpenIdConnectOptions>(FlowzerAuthenticationSchemes.OpenIdConnect, options =>
                        {
                            options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                                new OpenIdConnectConfiguration
                                {
                                    Issuer = Issuer,
                                    AuthorizationEndpoint = $"{Issuer}/protocol/openid-connect/auth",
                                    TokenEndpoint = $"{Issuer}/protocol/openid-connect/token",
                                    EndSessionEndpoint = $"{Issuer}/protocol/openid-connect/logout",
                                    SigningKeys = { SigningKey }
                                });
                        });
                    }
                }

                // Einzelne Tests ersetzen danach gezielt Discovery, Backchannel oder Logger.
                configureTestServices?.Invoke(services);
            });
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && temporaryDataProtectionPath is not null && Directory.Exists(temporaryDataProtectionPath))
            {
                Directory.Delete(temporaryDataProtectionPath, recursive: true);
            }
        }
    }

    private sealed class TestTransactionalStorageProvider(TestStorage storage) : ITransactionalStorageProvider
    {
        public ITransactionalStorage GetTransactionalStorage() => storage;
    }

    private sealed class TestStorage : ITransactionalStorage
    {
        public Guid? LastRequestedUserTaskUserId { get; set; }

        public IDefinitionStorage DefinitionStorage => new EmptyDefinitionStorage();

        public IFolderStorage FolderStorage { get; } = new InMemoryFolderStorage();
        public IMessageSubscriptionStorage SubscriptionStorage => new EmptySubscriptionStorage(this);
        public IInstanceStorage InstanceStorage => new EmptyInstanceStorage();
        public IFormStorage FormStorage => new EmptyFormStorage();
        public IServiceTaskStorage ServiceTaskStorage { get; } = new InMemoryServiceTaskStorage();
        public IAiConnectionStorage AiConnectionStorage { get; } = new TestAiConnectionStorage();

        public void CommitChanges()
        {
        }

        public void RollbackTransaction()
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class TestAiConnectionStorage : IAiConnectionStorage
    {
        private readonly Dictionary<Guid, AiConnection> _connections = [];

        public Task<IReadOnlyList<AiConnection>> List() =>
            Task.FromResult<IReadOnlyList<AiConnection>>(_connections.Values.ToArray());

        public Task<AiConnection?> Get(Guid id) => Task.FromResult(_connections.GetValueOrDefault(id));

        public Task<AiConnectionWriteResult> TryCreate(AiConnection connection)
        {
            if (!_connections.TryAdd(connection.Id, connection))
                return Task.FromResult(new AiConnectionWriteResult(AiConnectionWriteStatus.Conflict, null, 0));
            return Task.FromResult(new AiConnectionWriteResult(
                AiConnectionWriteStatus.Written, connection, connection.Revision));
        }

        public Task<AiConnectionWriteResult> TryUpdate(AiConnection connection, long expectedRevision)
        {
            if (!_connections.TryGetValue(connection.Id, out var current))
                return Task.FromResult(new AiConnectionWriteResult(AiConnectionWriteStatus.NotFound, null, 0));
            if (current.Revision != expectedRevision)
                return Task.FromResult(new AiConnectionWriteResult(
                    AiConnectionWriteStatus.Conflict, current, current.Revision));
            _connections[connection.Id] = connection;
            return Task.FromResult(new AiConnectionWriteResult(
                AiConnectionWriteStatus.Written, connection, connection.Revision));
        }
    }

    private sealed class EmptyDefinitionStorage : IDefinitionStorage
    {
        public Task StoreBinary(Guid guid, string data) => throw new NotSupportedException();
        public Task<string> GetBinary(Guid guid) => throw new NotSupportedException();
        public Task<Guid[]> GetAllBinaryDefinitions() => Task.FromResult(Array.Empty<Guid>());
        public Task<BpmnDefinition[]> GetAllDefinitions() => Task.FromResult(Array.Empty<BpmnDefinition>());
        public Task StoreDefinition(BpmnDefinition definition) => throw new NotSupportedException();
        public Task<Model.Version?> GetMaxVersionId(string modelId) => throw new NotSupportedException();
        public Task<BpmnDefinition> GetDefinitionById(Guid id) => throw new NotSupportedException();
        public Task<BpmnDefinition> GetLatestDefinition(string definitionId) => throw new NotSupportedException();
        public Task<BpmnDefinition?> GetDeployedDefinition(string definitionDefinitionId) => throw new NotSupportedException();
        public Task<ExtendedBpmnMetaDefinition[]> GetAllMetaDefinitions() => Task.FromResult(Array.Empty<ExtendedBpmnMetaDefinition>());
        public Task StoreMetaDefinition(BpmnMetaDefinition metaDefinition) => throw new NotSupportedException();
        public Task UpdateMetaDefinition(BpmnMetaDefinition metaDefinition) => throw new NotSupportedException();
        public Task<BpmnMetaDefinition> GetMetaDefinitionById(string id) => throw new NotSupportedException();
    }

    private sealed class EmptySubscriptionStorage(TestStorage storage) : IMessageSubscriptionStorage
    {
        public Task<IEnumerable<MessageSubscription>> GetAllMessageSubscriptions() => Task.FromResult(Enumerable.Empty<MessageSubscription>());
        public Task<IEnumerable<MessageSubscription>> GetMessageSubscription(string messageName, string? correlationKey, Guid? instanceId) => Task.FromResult(Enumerable.Empty<MessageSubscription>());
        public Task<IEnumerable<MessageSubscription>> GetMessageSubscription(Guid instanceId) => Task.FromResult(Enumerable.Empty<MessageSubscription>());
        public Task AddMessageSubscription(MessageSubscription messageSubscription) => Task.CompletedTask;
        public Task RemoveProcessMessageSubscriptionsByProcessInstanceId(Guid instanceId) => Task.CompletedTask;
        public Task RemoveAllProcessMessageSubscriptionsWithNoInstancedId(string metaDefinitionId) => Task.CompletedTask;
        public Task RemoveAllProcessSignalSubscriptionsWithNoInstanceId(string relatedDefinitionId) => Task.CompletedTask;

        public void AddSignalSubscription(SignalSubscription signalSubscription)
        {
        }

        public Task<IEnumerable<SignalSubscription>> GetSignalSubscriptions(Guid instanceId) => Task.FromResult(Enumerable.Empty<SignalSubscription>());

        public void RemoveProcessSingalSubscriptionsByProcessInstanceId(Guid instanceId)
        {
        }

        public Task<IEnumerable<UserTaskSubscription>> GetAllUserTasks(Guid instanceId) => Task.FromResult(Enumerable.Empty<UserTaskSubscription>());

        public Task<IEnumerable<ExtendedUserTaskSubscription>> GetAllUserTasksExtended(Guid userId)
        {
            storage.LastRequestedUserTaskUserId = userId;
            return Task.FromResult(Enumerable.Empty<ExtendedUserTaskSubscription>());
        }

        public Task AddUserTaskSubscription(UserTaskSubscription userTasks) => Task.CompletedTask;
        public Task RemoveUserTaskSubscription(Guid userTaskSubscriptionId) => Task.CompletedTask;

        public void RemoveAllUserTaskSubscriptionsByInstanceId(Guid instanceId)
        {
        }

        public Task RemoveAllUserTaskSubscriptionsWithNoInstanceId(string relatedDefinitionId) => Task.CompletedTask;
        public Task<IEnumerable<TimerSubscription>> GetAllTimerSubscriptions() => Task.FromResult(Enumerable.Empty<TimerSubscription>());
        public Task<IEnumerable<TimerSubscription>> GetTimerSubscriptions(Guid instanceId) => Task.FromResult(Enumerable.Empty<TimerSubscription>());
        public Task AddTimerSubscription(TimerSubscription timerSubscription) => Task.CompletedTask;
        public Task RemoveTimerSubscription(Guid timerSubscriptionId) => Task.CompletedTask;
        public Task RemoveProcessTimerSubscriptionsByProcessInstanceId(Guid instanceId) => Task.CompletedTask;
        public Task RemoveAllProcessTimerSubscriptionsWithNoInstanceId(string relatedDefinitionId) => Task.CompletedTask;
    }

    private sealed class EmptyInstanceStorage : IInstanceStorage
    {
        public Task<ProcessInstanceInfo> GetProcessInstance(Guid processInstanceId) => throw new FileNotFoundException();
        public Task AddOrUpdateInstance(ProcessInstanceInfo processInstanceInfo) => Task.CompletedTask;
        public Task<IEnumerable<ProcessInstanceInfo>> GetAllActiveInstances() => Task.FromResult(Enumerable.Empty<ProcessInstanceInfo>());
        public Task<IEnumerable<ProcessInstanceInfo>> GetAllInstances() => Task.FromResult(Enumerable.Empty<ProcessInstanceInfo>());
    }

    private sealed class EmptyFormStorage : IFormStorage
    {
        public Task SaveFormMetaData(FormMetadata formMetadata) => Task.CompletedTask;
        public Task<FormMetadata> GetFormMetaData(Guid formId) => throw new FileNotFoundException();
        public Task<IEnumerable<FormMetadata>> GetFormMetadatas() => Task.FromResult(Enumerable.Empty<FormMetadata>());
        public Task UpdateFormMetaData(FormMetadata formMetaData) => Task.CompletedTask;
        public Task DeleteFormMetaData(Guid formId) => Task.CompletedTask;
        public Task SaveForm(Form form) => Task.CompletedTask;
        public Task<Form> GetForm(Guid id) => throw new FileNotFoundException();
        public Task<IEnumerable<Form>> GetForms(Guid formId) => Task.FromResult(Enumerable.Empty<Form>());
        public Task DeleteForm(Guid id) => Task.CompletedTask;
        public Task<Model.Version> GetMaxVersion(Guid formId) => Task.FromResult(new Model.Version());
    }
}

/// <summary>Nur im Integrationstest registrierte Endpunkte fuer Cookie- und CSRF-Nachweise.</summary>
[ApiController]
[Route("__tests/bff")]
public sealed class BffTestController(BffMutationProbe mutationProbe) : ControllerBase
{
    [AllowAnonymous]
    [HttpGet("signin")]
    public async Task<IActionResult> SignInForTest([FromQuery] Guid userId, [FromQuery] bool hasAccess = true)
    {
        Claim[] claims =
        [
            new("iss", IssuerForTest),
            new("sub", userId.ToString()),
            new("name", "Ada Lovelace"),
            new("email", "ada@example.test"),
            new("groups", "/engineering"),
            new("roles", "modeler"),
            new("roles", "operator"),
            new("roles", "worker"),
            new("roles", "ai-user"),
            new("roles", "ai-manager"),
            new("resource_access", "{\"flowzer-api\":{\"roles\":[\"access\"]}}", JsonClaimValueTypes.Json)
        ];
        await HttpContext.SignInAsync("Flowzer.Cookie", new ClaimsPrincipal(new ClaimsIdentity(
            hasAccess ? claims : claims.Where(claim => claim.Type is not "roles" and not "resource_access"), "test")));
        return NoContent();
    }

    [Authorize(Policy = WebApiEngine.Auth.FlowzerPolicies.Access)]
    [HttpPost("mutate")]
    public IActionResult Mutate()
    {
        mutationProbe.Executions++;
        return NoContent();
    }

    private const string IssuerForTest = "https://issuer.test/realms/flowzer";
}

public sealed class BffMutationProbe
{
    public int Executions { get; set; }
}

using System.Net;
using FluentAssertions;

namespace WebApiEngine.Tests;

public partial class ApplicationRolesIntegrationTest
{
    // Testzweck: Betriebs- und Worker-Rolle sind unter /job getrennt. Jede Rolle erreicht mit
    // sich allein genau ihre Endpunkte; die blosse Anmeldung erreicht keinen davon.
    [TestCase("operator", true, false)]
    [TestCase("worker", false, true)]
    [TestCase(null, false, false)]
    public async Task JobEndpoints_ShouldRequireExactlyTheirOwnRole(string? role, bool operations, bool work)
    {
        await using var factory = CreateFactory(modelerRole: "modeler", operatorRole: "operator");
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(roles: role is null ? [] : [role]));
        var id = Guid.NewGuid().ToString("D");

        foreach (var (method, path, allowed) in new[]
                 {
                     (HttpMethod.Get, "/job", operations),
                     (HttpMethod.Post, $"/job/{id}/retry", operations),
                     (HttpMethod.Get, "/job/webhook", operations),
                     (HttpMethod.Post, "/job/webhook", operations),
                     (HttpMethod.Delete, $"/job/webhook/{id}", operations),
                     (HttpMethod.Post, "/job/fetch", work),
                     (HttpMethod.Post, $"/job/{id}/complete", work),
                     (HttpMethod.Post, $"/job/{id}/throw-error", work),
                     (HttpMethod.Post, $"/job/{id}/lease", work),
                     (HttpMethod.Post, $"/job/{id}/fail", work)
                 })
        {
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post)
                request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            (response.StatusCode != HttpStatusCode.Forbidden).Should().Be(allowed, $"{method} {path} als {role}");
        }
    }

    // Testzweck: Der echte kryptografische Bearer-/Operatorpfad bleibt vor dem
    // minimalen Read-only-Proof zwingend; eine normale Installation ohne TT-Bindung antwortet geschlossen 503.
    [TestCase("anonymous", HttpStatusCode.Unauthorized)]
    [TestCase("access", HttpStatusCode.Forbidden)]
    [TestCase("operator", HttpStatusCode.ServiceUnavailable)]
    public async Task TicketActionOperatorProof_ShouldRequireRealOperatorPolicyAndBoundInstallation(string actor, HttpStatusCode expected)
    {
        await using var factory = CreateFactory(modelerRole: "modeler", operatorRole: "operator");
        using var client = factory.CreateClient();
        if (actor != "anonymous") client.DefaultRequestHeaders.Authorization = Bearer(CreateToken(roles: actor == "operator" ? ["operator"] : []));
        using var response = await client.GetAsync($"/instance/{Guid.NewGuid():D}/ticket-action-operator-access");
        response.StatusCode.Should().Be(expected);
        if (actor == "operator") (await response.Content.ReadAsStringAsync()).Should().NotContain("ActorSubject");
    }
}

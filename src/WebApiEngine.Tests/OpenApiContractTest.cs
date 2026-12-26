using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace WebApiEngine.Tests;

/// <summary>
/// Haelt den API-Vertrag fest. Der Schnappschuss unter <c>docs/openapi.json</c> ist die
/// verabredete Aussenansicht; weicht die erzeugte Beschreibung davon ab, war entweder die
/// Aenderung gewollt und der Schnappschuss gehoert aktualisiert, oder sie war ein Versehen.
/// Ohne diesen Vergleich faellt eine stille Vertragsaenderung erst beim Client auf.
/// </summary>
[NonParallelizable]
public class OpenApiContractTest
{
    private const string SnapshotPath = "docs/openapi.json";

    // Testzweck: Das additive Outcome am bestehenden Instanz-DTO ist ein Stringenum mit exakt drei sicheren Werten;
    // technische State-Werte und Tokens werden nicht in einen Entscheidungsvertrag umgedeutet.
    [Test]
    public async Task InstanceOutcome_ShouldExposeTheAdditiveThreeValueStringContract()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var properties = schemas.GetProperty("ProcessInstanceInfoDto").GetProperty("properties");
        properties.GetProperty("outcome").GetProperty("$ref").GetString()
            .Should().Be("#/components/schemas/ProcessInstanceOutcomeDto");
        var outcome = schemas.GetProperty("ProcessInstanceOutcomeDto");
        outcome.GetProperty("type").GetString().Should().Be("string");
        outcome.GetProperty("enum").EnumerateArray().Select(item => item.GetString())
            .Should().BeEquivalentTo("Unknown", "Approved", "Rejected");
        properties.GetProperty("state").GetProperty("$ref").GetString()
            .Should().Be("#/components/schemas/ProcessInstanceStateDto");
    }

    // Testzweck: Generierte TT-Workerclients müssen den Body und sämtliche verbindlichen
    // Job-/Identitäts-/Entscheidungskoordinaten verlangen, nicht bool/Guid-Defaults erfinden.
    [Test]
    public async Task InitiatorJobAccess_ShouldRequireBodyAndEveryProofCoordinate()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var operation = root.GetProperty("paths").GetProperty("/job/{jobId}/initiator-access").GetProperty("post");
        operation.GetProperty("requestBody").GetProperty("required").GetBoolean().Should().BeTrue();
        foreach (var status in new[] { "200", "400", "404", "409", "503" })
            operation.GetProperty("responses").TryGetProperty(status, out _).Should().BeTrue();
        var schemas = root.GetProperty("components").GetProperty("schemas");
        schemas.GetProperty("ServiceTaskInitiatorAccessRequestDto").GetProperty("required")
            .EnumerateArray().Select(item => item.GetString()).Should().Contain("workerId");
        var proof = schemas.GetProperty("ServiceTaskInitiatorAccessDto");
        proof.GetProperty("required").EnumerateArray().Select(item => item.GetString()).Should().BeEquivalentTo(
            "jobId", "processInstanceId", "metaDefinitionId", "definitionId", "tokenId", "flowNodeId", "type",
            "initiatorIssuer", "initiatorSubject", "allowed", "checkedAtUtc");
        proof.GetProperty("properties").GetProperty("checkedAtUtc").GetProperty("format").GetString().Should().Be("date-time");
    }

    // Testzweck: Generierte Clients erkennen die optionale Versionsbindung und
    // den fachlichen 409 sowohl beim Formularabruf als auch beim tatsächlichen Start.
    [Test]
    public async Task DirectStart_ShouldDescribeExpectedDefinitionAndConflict()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var start = root.GetProperty("components").GetProperty("schemas").GetProperty("StartInstanceDto");
        start.GetProperty("properties").GetProperty("expectedDefinitionId").GetProperty("format")
            .GetString().Should().Be("uuid");
        start.TryGetProperty("required", out var required).Should().BeFalse("alte Aufrufer bleiben kompatibel");
        var paths = root.GetProperty("paths");
        var form = paths.GetProperty("/Definition/meta/{id}/start-form").GetProperty("get");
        form.GetProperty("parameters").EnumerateArray().Should().Contain(parameter =>
            parameter.GetProperty("name").GetString() == "expectedDefinitionId"
            && parameter.GetProperty("in").GetString() == "query");
        form.GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
        paths.GetProperty("/Definition/meta/{id}/instance").GetProperty("post")
            .GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
    }

    // Testzweck: Ein persönlicher Startlink verlangt die angezeigte Version auch
    // im generierten Vertrag. Startsnapshots enthalten keine künstliche Aufgabe/Draft.
    [Test]
    public async Task StartFormEmbedding_ShouldDescribeRequiredVersionAndSeparateSnapshot()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var paths = root.GetProperty("paths");
        var issue = paths.GetProperty("/definition/meta/{definitionId}/start-form-link").GetProperty("post");
        var version = issue.GetProperty("parameters").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == "expectedDefinitionId");
        version.GetProperty("required").GetBoolean().Should().BeTrue();
        issue.GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
        foreach (var (path, verb) in new[] {
            ("/identity-directory/start-forms/{definitionId}/fields/{fieldKey}/subjects", "get"),
            ("/identity-directory/start-forms/{definitionId}/fields/{fieldKey}/subjects/resolve", "post") })
        {
            var operation = paths.GetProperty(path).GetProperty(verb);
            operation.GetProperty("parameters").EnumerateArray().Should().Contain(item => item.GetProperty("name").GetString() == "expectedDefinitionId");
            operation.GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
        }
        var link = root.GetProperty("components").GetProperty("schemas").GetProperty("StartFormEmbedLinkDto").GetProperty("properties").GetProperty("formLink");
        link.GetProperty("nullable").GetBoolean().Should().BeTrue("ein Workflow ohne Startformular liefert ausdrücklich null");
        root.GetProperty("components").GetProperty("schemas").GetProperty("StartFormEmbedLinkDto").GetProperty("required")
            .EnumerateArray().Select(item => item.GetString()).Should().Contain("formLink");
        var properties = root.GetProperty("components").GetProperty("schemas").GetProperty("StartFormEmbedSnapshotDto").GetProperty("properties");
        properties.EnumerateObject().Select(item => item.Name).Should().BeEquivalentTo("definitionId", "relatedDefinitionId", "hostOrigin", "form");
        paths.GetProperty("/form-embed/start/redeem").GetProperty("post").GetProperty("responses").TryGetProperty("200", out _).Should().BeTrue();
    }

    // Testzweck: Hostneutrale Referenzen sind begrenzte optionale Startmetadaten,
    // nicht Teil von normalen Instanz-/Tokenantworten oder einer neuen Berechtigungsroute.
    [Test]
    public async Task DirectStart_ShouldDescribeOptionalBoundedExternalReferenceOnlyOnInput()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var schemas = document.RootElement.GetProperty("components").GetProperty("schemas");
        var start = schemas.GetProperty("StartInstanceDto");
        var reference = start.GetProperty("properties").GetProperty("externalReference");
        reference.GetProperty("type").GetString().Should().Be("string");
        reference.GetProperty("maxLength").GetInt32().Should().Be(128);
        reference.GetProperty("minLength").GetInt32().Should().Be(1);
        reference.GetProperty("nullable").GetBoolean().Should().BeTrue();
        foreach (var name in new[] { "TokenDto", "ProcessInstanceInfoDto" })
            schemas.GetProperty(name).GetProperty("properties").TryGetProperty("externalReference", out _).Should().BeFalse();
    }

    // Testzweck: Generierte Hostclients können Task, Definitionsversion und persönliche
    // Übernahme atomar binden; beide Abschlussrouten dokumentieren denselben 409-Vertrag.
    [Test]
    public async Task UserTaskCompletion_ShouldDescribeOptionalAtomicBinding()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var schema = root.GetProperty("components").GetProperty("schemas").GetProperty("UserTaskResultDto");
        var properties = schema.GetProperty("properties");
        foreach (var name in new[] { "expectedUserTaskId", "expectedDefinitionId" })
        {
            properties.GetProperty(name).GetProperty("format").GetString().Should().Be("uuid");
            properties.GetProperty(name).GetProperty("nullable").GetBoolean().Should().BeTrue();
        }
        properties.GetProperty("requireAssignedToCurrentUser").GetProperty("type").GetString().Should().Be("boolean");
        var required = schema.GetProperty("required").EnumerateArray().Select(item => item.GetString());
        required.Should().NotContain("expectedUserTaskId").And.NotContain("expectedDefinitionId")
            .And.NotContain("requireAssignedToCurrentUser", "bestehende Aufrufer bleiben kompatibel");
        foreach (var route in new[] { "/UserTask", "/Form/result" })
            root.GetProperty("paths").GetProperty(route).GetProperty("post").GetProperty("responses")
                .TryGetProperty("409", out _).Should().BeTrue();
    }

    // Testzweck: Auch lesende und nicht abschließende Hostaktionen binden Instanz/Version/Claim atomar;
    // alle drei Querybedingungen bleiben optional und 409 ist für generierte Clients sichtbar.
    [Test]
    public async Task UserTaskSideOperations_ShouldDescribeOptionalAtomicBinding()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var paths = document.RootElement.GetProperty("paths");
        foreach (var (path, verb) in new[] {
            ("/UserTask/{userTaskId}/claim", "post"), ("/UserTask/{userTaskId}/release", "post"),
            ("/UserTask/{userTaskId}/draft", "get"), ("/UserTask/{userTaskId}/draft", "put"),
            ("/UserTask/{userTaskId}/draft", "delete"), ("/usertask/{taskId}/form-link", "post"),
            ("/identity-directory/user-tasks/{taskId}/fields/{fieldKey}/subjects", "get"),
            ("/identity-directory/user-tasks/{taskId}/fields/{fieldKey}/subjects/resolve", "post") })
        {
            var operation = paths.GetProperty(path).GetProperty(verb);
            foreach (var name in new[] { "expectedProcessInstanceId", "expectedDefinitionId", "requireAssignedToCurrentUser" })
            {
                var parameter = operation.GetProperty("parameters").EnumerateArray()
                    .Should().ContainSingle(item => item.GetProperty("name").GetString() == name).Subject;
                parameter.GetProperty("in").GetString().Should().Be("query");
                (parameter.TryGetProperty("required", out var required) && required.GetBoolean()).Should().BeFalse();
            }
            operation.GetProperty("responses").TryGetProperty("409", out _).Should().BeTrue();
        }
    }

    // Testzweck: Persönlicher Rückzug ist eine authentisierte Mutation ohne frei
    // mitgegebenen Akteur; Clients sehen nur den sicheren Rückzugsstatus und Konflikte.
    [Test]
    public async Task Withdrawal_ShouldDescribePersonalMutationAndSafeProjection()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var operation = root.GetProperty("paths").GetProperty("/Instance/{instanceId}/withdraw").GetProperty("post");
        operation.TryGetProperty("requestBody", out _).Should().BeFalse();
        var responses = operation.GetProperty("responses");
        foreach (var status in new[] { "200", "404", "409" })
            responses.TryGetProperty(status, out _).Should().BeTrue();
        var properties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("ProcessInstanceInfoDto").GetProperty("properties");
        properties.GetProperty("wasWithdrawn").GetProperty("type").GetString().Should().Be("boolean");
        properties.TryGetProperty("withdrawal", out _).Should().BeFalse("Auditidentitäten bleiben intern");
    }

    // Testzweck: Die erzeugte OpenAPI-Beschreibung entspricht dem eingecheckten Schnappschuss.
    [Test]
    public async Task GeneratedOpenApiDocument_ShouldMatchTheCommittedSnapshot()
    {
        var current = await FetchDocument();
        var snapshotFile = ResolveSnapshotFile();

        // Ein gewollter Vertragswechsel wird hier neu festgeschrieben, statt den Test von Hand
        // nachzupflegen: scripts/ci/update-openapi-snapshot.sh setzt diese Variable.
        if (Environment.GetEnvironmentVariable("FLOWZER_UPDATE_OPENAPI_SNAPSHOT") == "1")
        {
            snapshotFile.Directory!.Create();
            await File.WriteAllTextAsync(snapshotFile.FullName, Normalize(current) + Environment.NewLine);
            Assert.Pass($"Schnappschuss aktualisiert: {snapshotFile.FullName}");
        }

        snapshotFile.Exists.Should().BeTrue(
            $"der Schnappschuss {SnapshotPath} gehoert ins Repository; erzeugen mit scripts/ci/update-openapi-snapshot.sh");

        var expected = Normalize(await File.ReadAllTextAsync(snapshotFile.FullName));
        var actual = Normalize(current);

        actual.Should().Be(expected,
            "die API-Beschreibung hat sich geaendert. War das gewollt, den Schnappschuss mit "
            + "scripts/ci/update-openapi-snapshot.sh neu erzeugen und mit einchecken.");
    }

    // Testzweck: Alle Fachendpunkte liefern denselben Umschlag. Ein Client soll Erfolg und
    // Fehler nicht je Endpunkt anders lesen muessen.
    [Test]
    public async Task AllJsonEndpoints_ShouldAnswerWithTheCommonEnvelope()
    {
        using var document = JsonDocument.Parse(await FetchDocument());

        // Ausnahmen mit Begruendung: XML liefert ein Dokument, Health ist ein Probe-Endpunkt
        // fuer Orchestratoren mit eigenem, schlankem Vertrag. Die BFF-Endpunkte sind der eigene
        // Browservertrag (siehe BffEndpoints_ShouldExposeTheDocumentedResponses).
        string[] exceptions = [
            "/bff/session",
            "/bff/csrf",
            "/bff/logout",
            "/definition/xml/{guid}",
            "/health",
            "/health/ready"
        ];

        var offenders = new List<string>();
        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            if (exceptions.Contains(path.Name))
            {
                continue;
            }

            foreach (var operation in path.Value.EnumerateObject())
            {
                if (!operation.Value.TryGetProperty("responses", out var responses)
                    || !responses.TryGetProperty("200", out var ok)
                    || !ok.TryGetProperty("content", out var content)
                    || !content.TryGetProperty("application/json", out var json)
                    || !json.TryGetProperty("schema", out var schema))
                {
                    continue;
                }

                // Swashbuckle benennt generische Typen als "<T>ApiStatusResult"; der Umschlag
                // ohne Nutzlast heisst schlicht "ApiStatusResult".
                var reference = ResolveSchemaName(schema);
                if (reference is not null && !reference.EndsWith("ApiStatusResult", StringComparison.Ordinal))
                {
                    offenders.Add($"{operation.Name.ToUpperInvariant()} {path.Name} -> {reference}");
                }
            }
        }

        offenders.Should().BeEmpty();
    }

    // Testzweck: Der Browservertrag des BFF bleibt explizit und darf nicht versehentlich in
    // den Legacy-ApiStatusResult-Umschlag oder in unbeschriebene Statuscodes zurückfallen.
    [Test]
    public async Task BffEndpoints_ShouldExposeTheDocumentedResponses()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var paths = document.RootElement.GetProperty("paths");

        var login = GetOperation(paths, "/bff/login", "get");
        GetResponse(login, "302").Should().NotBeNull();
        GetResponse(login, "404").Should().NotBeNull();
        GetProblemResponse(login, "400").Should().Be("#/components/schemas/ProblemDetails");
        GetProblemResponse(login, "502").Should().Be("#/components/schemas/ApiProblemDetails");

        var session = GetOperation(paths, "/bff/session", "get");
        GetResponseSchema(session, "200").Should().Be("#/components/schemas/BffSessionDto");
        GetResponse(session, "401").Should().NotBeNull();
        GetResponse(session, "404").Should().NotBeNull();

        var csrf = GetOperation(paths, "/bff/csrf", "get");
        GetResponseSchema(csrf, "200").Should().Be("#/components/schemas/BffCsrfDto");
        GetResponse(csrf, "401").Should().NotBeNull();
        GetResponse(csrf, "404").Should().NotBeNull();

        var logout = GetOperation(paths, "/bff/logout", "post");
        GetResponseSchema(logout, "200").Should().Be("#/components/schemas/BffLogoutResponseDto");
        GetResponse(logout, "204").Should().NotBeNull();
        GetProblemResponse(logout, "400").Should().Be("#/components/schemas/ProblemDetails");
        GetResponse(logout, "401").Should().NotBeNull();
        GetResponse(logout, "404").Should().NotBeNull();
    }

    // Testzweck: Status und manueller Keycloak-Abgleich besitzen einen expliziten
    // Operatorvertrag; Fehler verwenden Problem Details und der Status enthaelt keine Secrets.
    [Test]
    public async Task IdentityDirectoryEndpoints_ShouldExposeOnlyTheOperationalContract()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var paths = root.GetProperty("paths");

        var status = GetOperation(paths, "/identity-directory/status", "get");
        GetResponseSchema(status, "200").Should().Be("#/components/schemas/IdentityDirectoryStatusDtoApiStatusResult");
        GetProblemResponse(status, "503").Should().Be("#/components/schemas/ProblemDetails");

        var synchronization = GetOperation(paths, "/identity-directory/sync", "post");
        GetResponseSchema(synchronization, "202").Should().Be("#/components/schemas/IdentityDirectoryStatusDtoApiStatusResult");
        GetProblemResponse(synchronization, "404").Should().Be("#/components/schemas/ProblemDetails");
        GetProblemResponse(synchronization, "409").Should().Be("#/components/schemas/ProblemDetails");

        var statusSchema = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("IdentityDirectoryStatusDto").GetProperty("properties");
        statusSchema.TryGetProperty("issuer", out _).Should().BeFalse();
        statusSchema.TryGetProperty("serverUrl", out _).Should().BeFalse();
        statusSchema.TryGetProperty("clientSecret", out _).Should().BeFalse();
    }

    // Testzweck: Der hostneutrale Task-Deep-Link bleibt als datensparsamer Umschlag
    // beschrieben und verbirgt fremde wie unbekannte Aufgaben mit Problem Details.
    [Test]
    public async Task UserTaskDetailEndpoint_ShouldExposeTheEmbeddingContract()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var detail = GetOperation(
            document.RootElement.GetProperty("paths"), "/UserTask/{userTaskId}", "get");

        GetResponseSchema(detail, "200").Should()
            .Be("#/components/schemas/ExtendedUserTaskSubscriptionDtoApiStatusResult");
        GetProblemResponse(detail, "404").Should().Be("#/components/schemas/ProblemDetails");
    }

    // Testzweck: Die neue append-only Vorgangshistorie bleibt ein expliziter,
    // datensparsamer Vertrag und verwendet für verborgene Ressourcen Problem Details.
    [Test]
    public async Task ProcessHistoryEndpoint_ShouldExposeOnlyMinimalLifecycleFacts()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var history = GetOperation(root.GetProperty("paths"), "/Instance/{instanceId}/history", "get");

        GetResponseSchema(history, "200").Should()
            .Be("#/components/schemas/ProcessHistoryDtoApiStatusResult");
        GetProblemResponse(history, "404").Should().Be("#/components/schemas/ProblemDetails");

        var properties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("ProcessHistoryEventDto").GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo([
            "id", "userTaskId", "flowNodeId", "action", "revision", "occurredAtUtc"
        ]);
    }

    // Testzweck: Die technische Laufzeitprojektion ist als eigener 404-geschützter Vertrag
    // beschrieben und kann keine internen Token- oder Korrelationskennungen serialisieren.
    [Test]
    public async Task RuntimeDiagramEndpoint_ShouldExposeOnlyTheSanitizedProjection()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var operation = GetOperation(
            root.GetProperty("paths"), "/Instance/{instanceId}/runtime-diagram", "get");

        GetResponseSchema(operation, "200").Should()
            .Be("#/components/schemas/RuntimeDiagramDtoApiStatusResult");
        GetProblemResponse(operation, "404").Should().Be("#/components/schemas/ProblemDetails");

        var eventProperties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("RuntimeNodeEventDto").GetProperty("properties");
        eventProperties.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo([
            "id", "flowNodeId", "state", "occurredAtUtc"
        ]);
        eventProperties.TryGetProperty("tokenId", out _).Should().BeFalse();
        eventProperties.TryGetProperty("correlationId", out _).Should().BeFalse();
    }

    // Testzweck: Der neue Worker-Heartbeat beschreibt Erfolg und jeden erwartbaren Fehler
    // explizit; neue Clients duerfen nicht auf undokumentierte Legacy-Fehlerumschlaege treffen.
    [Test]
    public async Task ServiceTaskLeaseEndpoint_ShouldExposeProblemDetailsAndUtcExpiry()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var operation = GetOperation(root.GetProperty("paths"), "/job/{jobId}/lease", "post");

        GetResponseSchema(operation, "200").Should()
            .Be("#/components/schemas/RenewJobLeaseResultDtoApiStatusResult");
        GetProblemResponse(operation, "400").Should().Be("#/components/schemas/ProblemDetails");
        GetProblemResponse(operation, "404").Should().Be("#/components/schemas/ProblemDetails");
        GetProblemResponse(operation, "409").Should().Be("#/components/schemas/ProblemDetails");

        var required = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("RenewJobLeaseResultDto").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()).ToArray();
        required.Should().BeEquivalentTo("jobId", "lockedUntil");
    }

    // Testzweck: KI-Verbindungen besitzen einen vollstaendigen, revisionsgeschuetzten
    // OpenAPI-Vertrag; die Antwortprojektion enthaelt weder Secret-Wert noch Secret-Referenz.
    [Test]
    public async Task AiConnections_ShouldExposeSafeMetadataAndProblemDetails()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var paths = root.GetProperty("paths");
        var list = GetOperation(paths, "/ai/connection", "get");
        var create = GetOperation(paths, "/ai/connection", "post");
        var get = GetOperation(paths, "/ai/connection/{connectionId}", "get");
        var update = GetOperation(paths, "/ai/connection/{connectionId}", "put");
        var status = GetOperation(paths, "/ai/connection/{connectionId}/enabled", "put");

        GetResponseSchema(list, "200").Should().Be("#/components/schemas/AiConnectionDtoArrayApiStatusResult");
        GetResponseSchema(create, "201").Should().Be("#/components/schemas/AiConnectionDtoApiStatusResult");
        GetProblemResponse(create, "400").Should().Be("#/components/schemas/ApiProblemDetails");
        GetProblemResponse(create, "409").Should().Be("#/components/schemas/ApiProblemDetails");
        GetProblemResponse(get, "404").Should().Be("#/components/schemas/ApiProblemDetails");
        GetProblemResponse(update, "409").Should().Be("#/components/schemas/ApiProblemDetails");
        GetProblemResponse(status, "409").Should().Be("#/components/schemas/ApiProblemDetails");

        var responseProperties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("AiConnectionDto").GetProperty("properties");
        responseProperties.TryGetProperty("secretReference", out _).Should().BeFalse();
        responseProperties.TryGetProperty("secret", out _).Should().BeFalse();
        root.GetProperty("components").GetProperty("schemas")
            .GetProperty("CreateAiConnectionRequestDto").GetProperty("properties")
            .TryGetProperty("secretReference", out _).Should().BeTrue();
        responseProperties.TryGetProperty("allowedTools", out _).Should().BeTrue();
        root.GetProperty("components").GetProperty("schemas")
            .GetProperty("CreateAiConnectionRequestDto").GetProperty("properties")
            .TryGetProperty("allowedTools", out _).Should().BeTrue();
    }

    // Testzweck: Der Werkzeugkatalog ist ein rein lesbarer, versionierter OpenAPI-Vertrag
    // ohne Handler- oder Zielsystemdetails und kann deshalb von generischen Clients verwendet werden.
    [Test]
    public async Task AiTools_ShouldExposeOnlySafeVersionedContracts()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var operation = GetOperation(root.GetProperty("paths"), "/ai/tool", "get");

        GetResponseSchema(operation, "200").Should()
            .Be("#/components/schemas/AiToolDtoArrayApiStatusResult");
        var properties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("AiToolDto").GetProperty("properties");
        properties.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo([
            "id", "version", "name", "description", "inputSchema", "outputSchema",
            "sideEffect", "allowsPreApproval", "contractHash"
        ]);
        properties.TryGetProperty("implementation", out _).Should().BeFalse();
        properties.TryGetProperty("secretReference", out _).Should().BeFalse();
        properties.TryGetProperty("baseAddress", out _).Should().BeFalse();
    }

    // Testzweck: Capabilities, Vorabprüfung, Speichern und Deployment dokumentieren denselben
    // versionierten BPMN-Vertrag sowie strukturierte 422-Fehler für Modellieroberflächen.
    [Test]
    public async Task DefinitionEndpoints_ShouldExposeTheSharedBpmnCapabilityContract()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var paths = document.RootElement.GetProperty("paths");

        var capabilities = GetOperation(paths, "/Definition/capabilities", "get");
        GetResponseSchema(capabilities, "200").Should()
            .Be("#/components/schemas/BpmnCapabilityContractApiStatusResult");

        // Die Pruefung liefert den Vertrag und zusaetzlich ihre Hinweise; der Vertrag selbst
        // bleibt an derselben Stelle, damit bestehende Clients unveraendert lesen koennen.
        foreach (var validationPath in new[] { "/Definition/validate", "/Definition/validate/deployment" })
        {
            var validation = GetOperation(paths, validationPath, "post");
            GetResponseSchema(validation, "200").Should()
                .Be("#/components/schemas/BpmnValidationResultDtoApiStatusResult");
            GetProblemResponse(validation, "422").Should().Be("#/components/schemas/BpmnCapabilityProblemDetails");
        }

        var validationProperties = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("BpmnValidationResultDto").GetProperty("properties");
        validationProperties.TryGetProperty("contractVersion", out _).Should().BeTrue();
        validationProperties.TryGetProperty("elements", out _).Should().BeTrue();
        validationProperties.TryGetProperty("warnings", out _).Should().BeTrue();

        foreach (var path in new[] { "/Definition", "/Definition/deploy" })
        {
            var mutation = GetOperation(paths, path, "post");
            GetResponseSchema(mutation, "200").Should()
                .Be("#/components/schemas/BpmnDefinitionDtoApiStatusResult");
            GetProblemResponse(mutation, "422").Should().Be("#/components/schemas/BpmnCapabilityProblemDetails");
        }

        // Auch der Erfolgsfall traegt seine Hinweise: Speichern und Veroeffentlichen melden,
        // was auffiel, ohne dass es die Aktion verhindert haette.
        document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("BpmnDefinitionDto").GetProperty("properties")
            .TryGetProperty("warnings", out _).Should().BeTrue();

        var problemProperties = document.RootElement.GetProperty("components").GetProperty("schemas")
            .GetProperty("BpmnCapabilityProblemDetails").GetProperty("properties");
        problemProperties.TryGetProperty("code", out _).Should().BeTrue();
        problemProperties.TryGetProperty("issues", out _).Should().BeTrue();
        problemProperties.TryGetProperty("capabilityContractVersion", out _).Should().BeTrue();
        problemProperties.TryGetProperty("traceId", out _).Should().BeTrue();
    }

    // Testzweck: Die Abschnittsbibliothek bleibt ein expliziter hostneutraler Vertrag
    // mit konkreten Versionen, CAS-Entwuerfen und strukturierten Publish-Fehlern.
    [Test]
    public async Task FormSectionEndpoints_ShouldExposeVersionedAuthoringContract()
    {
        using var document = JsonDocument.Parse(await FetchDocument());
        var root = document.RootElement;
        var paths = root.GetProperty("paths");

        GetResponseSchema(GetOperation(paths, "/form-section", "get"), "200").Should()
            .Be("#/components/schemas/FormSectionMetadataDtoArrayApiStatusResult");
        GetResponseSchema(GetOperation(paths, "/form-section", "post"), "201").Should()
            .Be("#/components/schemas/FormSectionMetadataDtoApiStatusResult");
        GetResponseSchema(GetOperation(paths, "/form-section/{sectionId}/versions", "get"), "200").Should()
            .Be("#/components/schemas/FormSectionVersionSummaryDtoArrayApiStatusResult");
        GetResponseSchema(GetOperation(paths, "/form-section/{sectionId}/versions/{version}", "get"), "200").Should()
            .Be("#/components/schemas/FormSectionVersionDtoApiStatusResult");

        var saveDraft = GetOperation(paths, "/form-section/{sectionId}/draft", "put");
        GetResponseSchema(saveDraft, "200").Should()
            .Be("#/components/schemas/FormSectionAuthoringDraftDtoApiStatusResult");
        GetProblemResponse(saveDraft, "409").Should().Be("#/components/schemas/ApiProblemDetails");

        var publish = GetOperation(paths, "/form-section/{sectionId}/publish", "post");
        GetResponseSchema(publish, "200").Should()
            .Be("#/components/schemas/FormSectionVersionDtoApiStatusResult");
        GetProblemResponse(publish, "409").Should().Be("#/components/schemas/ApiProblemDetails");
        GetProblemResponse(publish, "422").Should().Be("#/components/schemas/ApiValidationProblem");

        var versionProperties = root.GetProperty("components").GetProperty("schemas")
            .GetProperty("FormSectionVersionDto").GetProperty("properties");
        versionProperties.EnumerateObject().Select(property => property.Name).Should().BeEquivalentTo([
            "id", "sectionId", "version", "sectionData"
        ]);

        var preview = GetOperation(paths, "/Form/{formId}/preview", "post");
        GetResponseSchema(preview, "200").Should()
            .Be("#/components/schemas/FormAuthoringPreviewDtoApiStatusResult");
        GetProblemResponse(preview, "422").Should().Be("#/components/schemas/ApiValidationProblem");
    }

    private static string? ResolveSchemaName(JsonElement schema)
    {
        if (schema.TryGetProperty("$ref", out var reference))
        {
            return reference.GetString()?.Split('/').Last();
        }

        // Arrays und Nullable-Wrapper zeigen ueber allOf/items auf das eigentliche Schema.
        if (schema.TryGetProperty("allOf", out var allOf) && allOf.GetArrayLength() > 0)
        {
            return ResolveSchemaName(allOf[0]);
        }

        return null;
    }

    private static JsonElement GetOperation(JsonElement paths, string path, string method)
    {
        paths.TryGetProperty(path, out var pathItem).Should().BeTrue($"der BFF-Endpunkt {path} muss beschrieben sein");
        pathItem.TryGetProperty(method, out var operation).Should().BeTrue($"{method.ToUpperInvariant()} {path} muss beschrieben sein");
        return operation;
    }

    private static JsonElement? GetResponse(JsonElement operation, string statusCode)
    {
        var responses = operation.GetProperty("responses");
        return responses.TryGetProperty(statusCode, out var response) ? response : null;
    }

    private static string? GetResponseSchema(JsonElement operation, string statusCode)
    {
        var response = GetResponse(operation, statusCode);
        if (response is null || !response.Value.TryGetProperty("content", out var content))
        {
            return null;
        }

        foreach (var mediaType in content.EnumerateObject())
        {
            if (mediaType.Value.TryGetProperty("schema", out var schema)
                && schema.TryGetProperty("$ref", out var reference))
            {
                return reference.GetString();
            }
        }

        return null;
    }

    private static string? GetProblemResponse(JsonElement operation, string statusCode)
    {
        var response = GetResponse(operation, statusCode);
        if (response is null || !response.Value.TryGetProperty("content", out var content)
            || !content.TryGetProperty("application/problem+json", out var mediaType)
            || !mediaType.TryGetProperty("schema", out var schema)
            || !schema.TryGetProperty("$ref", out var reference))
        {
            return null;
        }

        return reference.GetString();
    }

    private static async Task<string> FetchDocument()
    {
        await using var factory = new OpenApiFactory();
        using var client = factory.CreateClient();
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private static FileInfo ResolveSnapshotFile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "core-engine.sln")))
        {
            directory = directory.Parent;
        }

        directory.Should().NotBeNull("der Test laeuft innerhalb des Repositories");
        return new FileInfo(Path.Combine(directory!.FullName, SnapshotPath));
    }

    /// <summary>Zeilenenden und abschliessende Leerzeichen sollen den Vergleich nicht stoeren.</summary>
    private static string Normalize(string document) =>
        JsonSerializer.Serialize(
            JsonSerializer.Deserialize<JsonElement>(document),
            new JsonSerializerOptions { WriteIndented = true });

    private sealed class OpenApiFactory : WebApplicationFactory<Program>
    {
        private readonly string? _previousStorageRoot;
        private readonly string _storageRoot;

        public OpenApiFactory()
        {
            _previousStorageRoot = Environment.GetEnvironmentVariable(FilesystemStorageSystem.Storage.StorageRootEnvironmentVariableName);
            _storageRoot = Path.Combine(Path.GetTempPath(), "flowzer-openapi-test", Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable(FilesystemStorageSystem.Storage.StorageRootEnvironmentVariableName, _storageRoot);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Die Beschreibung wird nur im Development-Modus ausgeliefert.
            builder.UseSetting(WebHostDefaults.EnvironmentKey, "Development");
            builder.UseSetting("TimerScheduler:Enabled", "false");
            builder.UseSetting("RateLimiting:Enabled", "false");
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (!disposing)
            {
                return;
            }

            Environment.SetEnvironmentVariable(FilesystemStorageSystem.Storage.StorageRootEnvironmentVariableName, _previousStorageRoot);
            if (Directory.Exists(_storageRoot))
            {
                Directory.Delete(_storageRoot, recursive: true);
            }
        }
    }
}

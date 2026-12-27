using System.Text.Json;
using core_engine.Exceptions;
using StorageSystem.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using WebApiEngine.Shared;
using WebApiEngine.Forms;
using WebApiEngine.Idempotency;
using WebApiEngine.BusinessLogic;
using WebApiEngine.Ai;
using WebApiEngine.Auth;

namespace WebApiEngine.Middleware;

public static class ApiExceptionHandlingExtensions
{
    /// <summary>
    /// Liefert auch für unbehandelte Fehler konsistente JSON-Fehlerverträge,
    /// damit Frontend, Tests und Monitoring keine HTML-Fehlerseiten oder
    /// framework-spezifische Antworten interpretieren müssen.
    /// </summary>
    public static IApplicationBuilder UseFlowzerApiExceptionHandling(this IApplicationBuilder app)
    {
        return app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            SuppressDiagnosticsCallback = diagnostics => IsExpectedRejection(diagnostics.Exception),
            ExceptionHandler = async context =>
            {
                var exception = context.Features.Get<IExceptionHandlerPathFeature>()?.Error;
                if (exception is null)
                {
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsJsonAsync(new ApiStatusResult("An unexpected server error occurred."));
                    return;
                }

                context.Response.StatusCode = MapStatusCode(exception);
                if (exception is BffAuthorizationRejectedException rejection)
                {
                    context.RequestServices.GetRequiredService<ILogger<Controller.BffController>>()
                        .LogWarning("BFF authorization rejected: error={error} error_description={error_description}",
                            rejection.Error, rejection.Description);
                    // Ohne Fetch-Metadaten entscheidet allein die explizite HTML-Anforderung.
                    if ((!context.Request.Headers.TryGetValue("Sec-Fetch-Mode", out var mode) || mode == "navigate")
                        && context.Request.GetTypedHeaders().Accept?.Any(value =>
                            value.MediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                            && (value.Quality ?? 1) > 0) == true)
                    {
                        context.Response.Redirect(rejection.Error switch
                        {
                            "access_denied" => "/?signin=denied",
                            "login_required" or "interaction_required" or "consent_required"
                                or "account_selection_required" => "/?signin=retry",
                            _ => "/?signin=rejected"
                        });
                        return;
                    }

                    var problem = new ApiProblemDetails
                    {
                        Status = context.Response.StatusCode,
                        Title = "Anmeldung abgelehnt",
                        Detail = rejection.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "bff.authorization-rejected";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is WorkflowVersionConflictException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The displayed workflow version has changed.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "workflow.definition_changed";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is UserTaskBindingConflictException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The displayed user-task definition has changed.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "user_task.binding_conflict";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is IdempotencyConflictException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The idempotency key conflicts with an earlier request.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is UserTaskDraftConflictException draftConflict)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The user-task draft has changed.",
                        Detail = draftConflict.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "task_draft.revision_conflict";
                    problem.Extensions["expectedRevision"] = draftConflict.ExpectedRevision;
                    problem.Extensions["currentRevision"] = draftConflict.CurrentRevision;
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is FormAuthoringConflictException formConflict)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The form-authoring draft has changed.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "form_draft.revision_conflict";
                    problem.Extensions["expectedRevision"] = formConflict.ExpectedRevision;
                    problem.Extensions["currentRevision"] = formConflict.CurrentRevision;
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is FormSectionAuthoringConflictException sectionConflict)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The form-section authoring draft has changed.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "form_section_draft.revision_conflict";
                    problem.Extensions["expectedRevision"] = sectionConflict.ExpectedRevision;
                    problem.Extensions["currentRevision"] = sectionConflict.CurrentRevision;
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is AiConnectionConflictException connectionConflict)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The AI connection has changed.",
                        Detail = connectionConflict.Message,
                        Type = "about:blank",
                        Instance = "/ai/connection"
                    };
                    problem.Extensions["code"] = "ai_connection.revision_conflict";
                    problem.Extensions["expectedRevision"] = connectionConflict.ExpectedRevision;
                    problem.Extensions["currentRevision"] = connectionConflict.CurrentRevision;
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is AiConnectionNotFoundException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status404NotFound,
                        Title = "The AI connection was not found.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = "/ai/connection"
                    };
                    problem.Extensions["code"] = "ai_connection.not_found";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is FormSectionNotFoundException or FormSectionVersionNotFoundException)
                {
                    var isVersion = exception is FormSectionVersionNotFoundException;
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status404NotFound,
                        Title = isVersion ? "The form section version was not found." : "The form section was not found.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        // Keine angefragten Abschnitts- oder Versionskennungen in der
                        // Fehlerprojektion; der traceId identifiziert den konkreten Vorgang.
                        Instance = "/form-section"
                    };
                    problem.Extensions["code"] = isVersion
                        ? "form_section.version_not_found"
                        : "form_section.not_found";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is UserTaskLifecycleConflictException lifecycleConflict)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status409Conflict,
                        Title = "The user-task assignment has changed.",
                        Detail = lifecycleConflict.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "user_task.revision_conflict";
                    problem.Extensions["expectedRevision"] = lifecycleConflict.ExpectedRevision;
                    problem.Extensions["currentRevision"] = lifecycleConflict.CurrentRevision;
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is UserTaskDraftPayloadTooLargeException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status413PayloadTooLarge,
                        Title = "The user-task draft is too large.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["code"] = "task_draft.payload_too_large";
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is UserTaskNotificationUnavailableException)
                {
                    var problem = new ApiProblemDetails
                    {
                        Status = StatusCodes.Status503ServiceUnavailable,
                        Title = "User-task notifications are unavailable.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(
                        problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (exception is BpmnCapabilityValidationException capabilityFailure)
                {
                    var problem = new BpmnCapabilityProblemDetails
                    {
                        Status = StatusCodes.Status422UnprocessableEntity,
                        Title = "The BPMN model contains an unsupported capability.",
                        Detail = capabilityFailure.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path,
                        CapabilityContractVersion = capabilityFailure.ContractVersion,
                        TraceId = context.TraceIdentifier,
                        Issues = capabilityFailure.Issues.Select(issue => new BpmnCapabilityIssueDto(
                            issue.Code, "error", issue.ElementId, issue.PropertyPath, issue.Message)).ToArray()
                    };
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                if (context.Response.StatusCode == StatusCodes.Status422UnprocessableEntity)
                {
                    var fields = exception is FormSubmissionException form
                        ? form.Errors.ToDictionary(pair => pair.Key, pair => pair.Value)
                        : new Dictionary<string, string[]>();
                    var problem = new ApiValidationProblem(fields)
                    {
                        Status = StatusCodes.Status422UnprocessableEntity,
                        Title = "The request could not be processed.",
                        Detail = exception.Message,
                        Type = "about:blank",
                        Instance = context.Request.Path
                    };
                    if (exception is FormPublicationValidationException
                        {
                            InnerException: FormContractException contractException
                        })
                    {
                        // Formularreferenzen werden serverseitig validiert. Der stabile,
                        // wertefreie Code ist fuer UI/SDK belastbarer als der Detailtext.
                        problem.Extensions["code"] = contractException.Code;
                    }
                    problem.Extensions["traceId"] = context.TraceIdentifier;
                    await context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json");
                    return;
                }
                context.Response.ContentType = "application/json";

                var errorMessage = exception is BffSessionUnavailableException ? exception.Message : context.Response.StatusCode >= StatusCodes.Status500InternalServerError
                    ? "An unexpected server error occurred."
                    : exception.Message;

                var payload = new ApiStatusResult
                {
                    Successful = false,
                    ErrorMessage = errorMessage
                };

                await context.Response.WriteAsJsonAsync(payload);
            }
        });
    }

    /// <summary>
    /// Erwartete fachliche Ablehnung mit eigenem Ausnahmetyp. Allgemeine .NET-Ausnahmen wie ArgumentException
    /// können auch Programmierfehler sein und behalten deshalb trotz 4xx ihre volle Diagnose. Dasselbe gilt für
    /// FlowzerRuntimeException, hinter der auch ein unerwarteter Engine-Zustand stehen kann.
    /// </summary>
    internal static bool IsExpectedRejection(Exception exception) =>
        MapStatusCode(exception) is >= 400 and < 500
        && exception is not FlowzerRuntimeException
        && exception.GetType().Namespace?.StartsWith("System", StringComparison.Ordinal) != true;

    private static int MapStatusCode(Exception exception)
    {
        return exception switch
        {
            BffAuthorizationRejectedException => StatusCodes.Status502BadGateway,
            BadHttpRequestException badHttpRequest => badHttpRequest.StatusCode,
            DefinitionStorageConflictException or IdempotencyConflictException or WorkflowVersionConflictException or UserTaskDraftConflictException
                or FormAuthoringConflictException
                or FormSectionAuthoringConflictException
                or AiConnectionConflictException
                or UserTaskLifecycleConflictException
                or UserTaskBindingConflictException => StatusCodes.Status409Conflict,
            UserTaskDraftPayloadTooLargeException => StatusCodes.Status413PayloadTooLarge,
            UserTaskNotificationUnavailableException or BffSessionUnavailableException => StatusCodes.Status503ServiceUnavailable,
            FileNotFoundException or KeyNotFoundException => StatusCodes.Status404NotFound,
            ArgumentException or FormatException or JsonException => StatusCodes.Status400BadRequest,
            UnauthorizedAccessException => StatusCodes.Status401Unauthorized,
            NotImplementedException => StatusCodes.Status501NotImplemented,

            // Modell- und Laufzeitfehler der Engine sind fachliche Fehler im BPMN,
            // keine Serverstörung. Eine Meldung wie "SequenceFlow without a Condition
            // and not default for Exclusive Gateway" muss die modellierende Person
            // lesen können — als 500 würde sie maskiert und wäre in der Oberfläche
            // nicht diagnostizierbar.
            // Eine DMN-Datei, die sich nicht lesen laesst, und eine Tabelle, die ihrer eigenen
            // Trefferregel widerspricht, sind fachliche Fehler im Modell — dieselbe Einordnung
            // wie beim BPMN. Die Meldung des DMN-Kerns nennt die Decision und die Regeln und
            // muss die modellierende Person erreichen, statt als 500 maskiert zu werden.
            FormSubmissionException or FormPublicationValidationException or FlowzerRuntimeException
                or FlowzerModelParseException or ModelValidationException
                or FlowzerDmn.Exceptions.DmnException =>
                StatusCodes.Status422UnprocessableEntity,

            _ => StatusCodes.Status500InternalServerError
        };
    }
}

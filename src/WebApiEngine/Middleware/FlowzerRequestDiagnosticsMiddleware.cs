using System.Diagnostics;
using core_engine.Exceptions;
using Microsoft.AspNetCore.Diagnostics;
using WebApiEngine.BusinessLogic;
using WebApiEngine.Diagnostics;
using WebApiEngine.Forms;

namespace WebApiEngine.Middleware;

/// <summary>
/// Ergänzt kleine, fokussierte Diagnoseinformationen für zentrale API-Pfade,
/// ohne eine komplette Observability-Plattform vorauszusetzen.
/// </summary>
public sealed class FlowzerRequestDiagnosticsMiddleware(
    RequestDelegate next,
    ILogger<FlowzerRequestDiagnosticsMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.HasValue ? context.Request.Path.Value! : "/";
        var method = context.Request.Method;
        // Nur serverdefinierte Endpoint-Metadaten protokollieren. Der rohe Pfad kann
        // Freitext, Steuerzeichen oder personenbezogene Objektkennungen enthalten.
        var routeName = context.GetEndpoint()?.DisplayName ?? "unmatched";

        using var diagnosticsActivity = Activity.Current is null
            ? FlowzerDiagnostics.ActivitySource.StartActivity("flowzer.request", ActivityKind.Internal)
            : null;
        var activity = Activity.Current ?? diagnosticsActivity;
        activity?.SetTag("http.method", method);
        activity?.SetTag("url.path", path);
        activity?.SetTag("flowzer.route_name", routeName);

        var stopwatch = Stopwatch.StartNew();

        await next(context);

        stopwatch.Stop();

        var statusCode = context.Response.StatusCode;
        FlowzerDiagnostics.RecordHttpRequest(method, routeName, statusCode, stopwatch.Elapsed);

        activity?.SetTag("http.status_code", statusCode);
        activity?.SetTag("flowzer.duration_ms", stopwatch.Elapsed.TotalMilliseconds);

        if (!ShouldLog(path, method, statusCode, stopwatch.Elapsed))
        {
            return;
        }

        if (context.Features.Get<IExceptionHandlerFeature>() is { } handled
            && ApiExceptionHandlingExtensions.IsExpectedRejection(handled.Error))
        {
            var route = (handled.Endpoint as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            logger.LogInformation("Handled route {RouteName} with status {StatusCode} and error code {ErrorCode}.",
                route, statusCode, GetErrorCode(handled.Error));
            return;
        }

        var logLevel = statusCode >= StatusCodes.Status500InternalServerError
            ? LogLevel.Error
            : statusCode >= StatusCodes.Status400BadRequest || stopwatch.Elapsed >= TimeSpan.FromSeconds(1)
                ? LogLevel.Warning
                : LogLevel.Information;

        var activityTraceId = activity?.TraceId.ToString();
        var activitySpanId = activity?.SpanId.ToString();

        logger.Log(
            logLevel,
            "Handled route {RouteName} with status {StatusCode} in {DurationMs:0.0} ms (RequestId: {RequestId}, ActivityTraceId: {ActivityTraceId}, ActivitySpanId: {ActivitySpanId}).",
            routeName,
            statusCode,
            stopwatch.Elapsed.TotalMilliseconds,
            context.TraceIdentifier,
            activityTraceId,
            activitySpanId);
    }

    private static string GetErrorCode(Exception error)
    {
        var code = error switch
        {
            FormSubmissionException form => form.Errors.Values.SelectMany(codes => codes).FirstOrDefault(),
            FormPublicationValidationException { InnerException: FormContractException contract } => contract.Code,
            BpmnCapabilityValidationException capability => capability.Code,
            _ => null
        };
        return string.IsNullOrWhiteSpace(code) ? error.GetType().Name : code;
    }

    private static bool ShouldLog(string path, string method, int statusCode, TimeSpan duration)
    {
        if (path.StartsWith("/health", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (statusCode >= StatusCodes.Status400BadRequest)
        {
            return true;
        }

        if (!HttpMethods.IsGet(method))
        {
            return true;
        }

        return duration >= TimeSpan.FromSeconds(1);
    }
}

public static class FlowzerRequestDiagnosticsExtensions
{
    public static IApplicationBuilder UseFlowzerRequestDiagnostics(this IApplicationBuilder app)
    {
        return app.UseMiddleware<FlowzerRequestDiagnosticsMiddleware>();
    }
}

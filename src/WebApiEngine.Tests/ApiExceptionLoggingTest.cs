using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using core_engine.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WebApiEngine.Forms;
using WebApiEngine.Middleware;

namespace WebApiEngine.Tests;

public sealed class ApiExceptionLoggingTest
{
    private const string Route = "/forms/{formId}/submit";
    private const string Path = "/forms/route-marker/submit";

    // Testzweck: Der 422-Vertrag bleibt erhalten, im Log stehen nur Routenmuster, Status und Fehlercode.
    [Test]
    public async Task InvalidSubmission_ReturnsValidationProblemAndLogsSafeInformation()
    {
        var failure = new FormSubmissionException(new Dictionary<string, string[]>
        {
            ["fieldMarker"] = ["selection.invalid"]
        });
        var logs = new LogProvider();
        using var host = await StartHostAsync(logs, failure);
        using var client = host.GetTestClient();
        using var response = await client.PostAsJsonAsync(Path + "?filter=query-marker",
            new { fieldMarker = "value-marker" });

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.That(problem.GetProperty("status").GetInt32(), Is.EqualTo(422));
        Assert.That(problem.GetProperty("type").GetString(), Is.EqualTo("about:blank"));
        Assert.That(problem.GetProperty("title").GetString(), Is.EqualTo("The request could not be processed."));
        Assert.That(problem.GetProperty("detail").GetString(), Is.EqualTo(failure.Message));
        Assert.That(problem.GetProperty("instance").GetString(), Is.EqualTo(Path));
        Assert.That(problem.GetProperty("successful").GetBoolean(), Is.False);
        Assert.That(problem.GetProperty("errorMessage").GetString(), Is.EqualTo(failure.Message));
        Assert.That(problem.GetProperty("traceId").GetString(), Is.Not.Null.And.Not.Empty);
        var errors = problem.GetProperty("errors").GetProperty("fieldMarker");
        Assert.That(errors.GetArrayLength(), Is.EqualTo(1));
        Assert.That(errors[0].GetString(), Is.EqualTo("selection.invalid"));

        Assert.That(logs.Entries.Where(entry => entry.Level >= LogLevel.Warning), Is.Empty);
        // Request-Start/-Ende enthalten die konkrete URL. ExceptionHandlerMiddleware bleibt in der Prüfung.
        var entries = logs.Entries.Where(entry => entry.Category != "Microsoft.AspNetCore.Hosting.Diagnostics").ToArray();
        Assert.That(entries.Count(entry => entry.Level == LogLevel.Information
            && entry.Message.Contains(Route) && entry.Message.Contains("422")
            && entry.Message.Contains("selection.invalid")
            && entry.Message.Contains(problem.GetProperty("traceId").GetString()!)), Is.EqualTo(1));
        foreach (var entry in entries)
        {
            Assert.That(entry.Exception, Is.Null);
            Assert.That(entry.Message, Does.Not.Contain("route-marker").And.Not.Contain("query-marker")
                .And.Not.Contain("value-marker").And.Not.Contain("fieldMarker")
                .And.Not.Contain(failure.Message).And.Not.Contain(nameof(FormSubmissionException)));
        }
    }

    // Testzweck: Ein unerwarteter Fehler liefert 500 und bleibt samt Originalexception und Stacktrace diagnostizierbar.
    // Das gilt auch für allgemeine .NET-Ausnahmen und Engine-Fehler mit 4xx, weil dahinter ein Programmierfehler stecken kann.
    [TestCase(typeof(InvalidOperationException), HttpStatusCode.InternalServerError)]
    [TestCase(typeof(ArgumentNullException), HttpStatusCode.BadRequest)]
    [TestCase(typeof(FlowzerRuntimeException), HttpStatusCode.UnprocessableEntity)]
    public async Task UnexpectedFailure_LogsOriginalException(Type type, HttpStatusCode expectedStatus)
    {
        var failure = (Exception)Activator.CreateInstance(type, "Unexpected test failure")!;
        var logs = new LogProvider();
        using var host = await StartHostAsync(logs, failure);
        using var client = host.GetTestClient();
        using var response = await client.PostAsync(Path, null);

        Assert.That(response.StatusCode, Is.EqualTo(expectedStatus));
        var errors = logs.Entries.Where(entry => entry.Level == LogLevel.Error);
        Assert.That(errors.Select(entry => entry.Exception), Has.Some.SameAs(failure));
    }

    private static Task<IHost> StartHostAsync(LogProvider logs, Exception failure) =>
        new HostBuilder()
            .ConfigureLogging(logging => logging.AddProvider(logs))
            .ConfigureWebHost(web => web.UseTestServer()
                .ConfigureServices(services => services.AddRouting())
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseFlowzerRequestDiagnostics();
                    app.UseFlowzerApiExceptionHandling();
                    app.UseEndpoints(endpoints => endpoints.MapPost(Route, (HttpContext _) => throw failure));
                }))
            .StartAsync();

    private sealed record LogEntry(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class LogProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);
        public void Dispose() { }

        private sealed class Logger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception), exception));
        }
    }
}

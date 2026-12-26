using System.Runtime.InteropServices;
using StorageSystem;
using WebApiEngine;
using WebApiEngine.Auth;
using WebApiEngine.Background;
using WebApiEngine.BusinessLogic;
using WebApiEngine.Diagnostics;
using WebApiEngine.Jobs;
using WebApiEngine.IdentityDirectory;
using WebApiEngine.Limits;
using WebApiEngine.Middleware;
using WebApiEngine.Persistence;
using WebApiEngine.Ai;
using WebApiEngine.Connectors;
using WebApiEngine.InboundTriggers;
using WebApiEngine.Configuration;

// stdin zuerst einlösen: Vor Konfigurationsbindung und jedem API-/Migrationsstart.
// Der Modus ist explizit; normale Installationen behalten ihre bisherige Konfiguration.
var secretInput = await RuntimeSecretInput.LoadAsync(args);
if (!secretInput.Accepted)
{
    Console.Error.WriteLine(RuntimeSecretInput.RejectionMessage);
    return 2;
}
args = secretInput.Arguments;
WebApplicationBuilder builder;
try
{
    builder = WebApplication.CreateBuilder(args);
    if (secretInput.Selected && !RuntimeSecretConfiguration.TryApply(secretInput, builder.Configuration))
    {
        Console.Error.WriteLine(RuntimeSecretInput.RejectionMessage);
        return 2;
    }
}
catch (Exception) when (secretInput.Selected)
{
    // Keine Parser-/Provider-Ausnahme mit möglicherweise sensiblen Nutzlasten ausgeben.
    Console.Error.WriteLine(RuntimeSecretInput.RejectionMessage);
    return 2;
}

// Getrennter Migrationsschritt (Compose-Dienst `migrate` bzw. manuell): keine Host-Pipeline,
// nur die Datenbank auf den Stand der eingebetteten Migrationen bringen. RunMigrationsAsync
// faengt jeden Fehler selbst und liefert dann 1; hier darf keine Ausnahme mehr heraus, sonst
// endet der Prozess als PID 1 im Container nicht sauber (#366). Das Entsorgen der LoggerFactory
// vor dem Return schreibt die gepufferte Konsolenausgabe, bevor der Prozess endet.
// SIGTERM (docker stop) und SIGINT brechen den Lauf ueber ein Token ab: Der Migrator verwirft
// seine Transaktion, und der Prozess endet mit 130 statt hart. Ein zweites Signal beendet ihn
// sofort (Standardverhalten der Laufzeit).
if (FlowzerStorageExtensions.IsMigrationRun(args))
{
    using var migrationCancellation = new CancellationTokenSource();
    void CancelMigration(PosixSignalContext context)
    {
        if (migrationCancellation.IsCancellationRequested)
        {
            return;
        }

        context.Cancel = true;
        migrationCancellation.Cancel();
    }

    using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, CancelMigration);
    using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, CancelMigration);

    int migrationExitCode;
    using (var migrationLoggerFactory = LoggerFactory.Create(logging => logging.AddConsole()))
    {
        migrationExitCode = await FlowzerStorageExtensions.RunMigrationsAsync(
            builder.Configuration, migrationLoggerFactory.CreateLogger("Migrations"), migrationCancellation.Token);
    }

    return migrationExitCode;
}

// Konfigurationspruefung (`--check-config`): Ablage- und Authentifizierungsoptionen validieren
// bereits beim Registrieren hart. Ein Abbruch dort soll als benannte Zeile erscheinen und nicht
// als rohe Ausnahme, deshalb werden genau diese beiden Abschnitte vorab einzeln gebunden.
if (ConfigurationCheck.IsConfigurationCheckRun(args)
    && ConfigurationCheck.TryDescribeEagerOptionFailure(builder.Configuration, out var eagerOptionFailure))
{
    return ConfigurationCheck.Report([eagerOptionFailure], Console.Out);
}

builder.Services.AddControllers().AddJsonOptions(options =>
{
    options.JsonSerializerOptions.ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles;
    options.JsonSerializerOptions.WriteIndented = true;
    options.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

// Add services to the container.
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options => options.SchemaFilter<WebApiEngine.FormEmbedding.StartFormEmbedSchemaFilter>());
builder.Services.AddHttpContextAccessor();
builder.Services.AddFlowzerStorage(builder.Configuration);
builder.Services.AddSingleton<ICurrentUserContextAccessor, HttpContextCurrentUserContextAccessor>();
builder.Services.AddSingleton<TimerSchedulerDiagnosticsState>();
builder.Services.AddSingleton<InstanceRetentionDiagnosticsState>();
builder.Services.AddFlowzerObservability(builder.Configuration);
builder.Services.AddSingleton<FormBusinessLogic>();
builder.Services.AddScoped<FormAuthoringService>();
builder.Services.AddScoped<FormCompatibilityService>();
builder.Services.AddScoped<FormSectionAuthoringService>();
builder.Services.AddSingleton<DefinitionBusinessLogic>();
builder.Services.AddSingleton<FolderBusinessLogic>();
builder.Services.AddOptions<InstanceMigrationOptions>()
    .Bind(builder.Configuration.GetSection(InstanceMigrationOptions.SectionName))
    .Validate(options => options.IsValid(), "InstanceMigration:BlockedStartClientIds configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<BpmnBusinessLogic>();
builder.Services.AddScoped<UserTaskCompletionService>();
builder.Services.AddScoped<UserTaskDraftService>();
builder.Services.AddScoped<WebApiEngine.FormEmbedding.FormEmbedLinkService>();
builder.Services.AddScoped<WebApiEngine.FormEmbedding.StartFormEmbedLinkService>();
builder.Services.AddHostedService<WebApiEngine.FormEmbedding.FormEmbedGrantCleanupService>();
builder.Services.AddOptions<WebApiEngine.FormEmbedding.FormEmbeddingOptions>()
    .Bind(builder.Configuration.GetSection(WebApiEngine.FormEmbedding.FormEmbeddingOptions.SectionName))
    .Validate(options => options.IsValid(), "Form embedding configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddScoped<UserTaskLifecycleService>();
builder.Services.AddScoped<UserTaskNotificationService>();
builder.Services.AddSingleton<UserTaskDeadlineService>();
builder.Services.AddScoped<InstanceAccessService>();
builder.Services.AddScoped<WorkflowOutcomeProjector>();
// Nicht ValidateOnStart: falsche/mehrdeutige Bindungen bleiben ohne fachliche Aussage.
builder.Services.AddOptions<WorkflowOutcomeOptions>()
    .Bind(builder.Configuration.GetSection(WorkflowOutcomeOptions.SectionName));
builder.Services.AddScoped<RuntimeDiagramService>();
builder.Services.AddScoped<WorkflowAnalyticsService>();
builder.Services.AddSingleton<AiToolRegistry>();
builder.Services.AddScoped<AiConnectionService>();
builder.Services.AddOptions<FlowzerAiOptions>()
    .Bind(builder.Configuration.GetSection(FlowzerAiOptions.SectionName))
    .Validate(options => options.IsValid(), "AI configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<IAiSecretStore, EnvironmentAiSecretStore>();
builder.Services.AddSingleton(serviceProvider =>
    serviceProvider.GetRequiredService<IStorageSystem>().AiConnectionStorage);
builder.Services.AddHttpClient("flowzer-ai-provider", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(["Authorization", "x-api-key"]);
builder.Services.AddSingleton<IAiProviderAdapter>(serviceProvider => new OpenAiResponsesAdapter(
    serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient("flowzer-ai-provider")));
builder.Services.AddSingleton<IAiHostAddressResolver, SystemAiHostAddressResolver>();
builder.Services.AddSingleton<IAiSocketDialer, SystemAiSocketDialer>();
builder.Services.AddSingleton<AiResolvedEndpointResolver>();
builder.Services.AddSingleton<PinnedAiSocketConnector>();
builder.Services.AddSingleton<PinnedAiHttpClientLeaseFactory>();
builder.Services.AddSingleton<IAiProviderAdapter>(serviceProvider => new OpenAiCompatibleChatAdapter(
    serviceProvider.GetRequiredService<PinnedAiHttpClientLeaseFactory>()));
builder.Services.AddSingleton<IAiProviderAdapter>(serviceProvider => new AnthropicMessagesAdapter(
    serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient("flowzer-ai-provider")));
builder.Services.AddSingleton<AiProviderRegistry>();
builder.Services.AddSingleton<AiInferenceGateway>();
builder.Services.AddSingleton<IAiInferenceGateway>(serviceProvider =>
    serviceProvider.GetRequiredService<AiInferenceGateway>());
builder.Services.AddSingleton(serviceProvider =>
    serviceProvider.GetRequiredService<IStorageSystem>().AiRunStorage);
builder.Services.AddOptions<AiRunExecutionOptions>()
    .Bind(builder.Configuration.GetSection(AiRunExecutionOptions.SectionName))
    .Validate(options => options.IsValid(), "AI run execution configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton(serviceProvider =>
    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<AiRunExecutionOptions>>()
        .Value.ToPolicy());
builder.Services.AddSingleton<AiRunExecutor>();
builder.Services.AddHostedService<AiRunBackgroundService>();
builder.Services.AddScoped<UserTaskViewService>();
builder.Services.AddSingleton<FormKeyResolver>();
builder.Services.AddScoped<WebApiEngine.ProcessPackages.ProcessPackageService>();
builder.Services.AddOptions<UserTaskDeadlineOptions>()
    .Bind(builder.Configuration.GetSection(UserTaskDeadlineOptions.SectionName))
    .Validate(options => options.IsValid(), "UserTaskDeadlines configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton(serviceProvider =>
    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<UserTaskDeadlineOptions>>()
        .Value.ToPolicy());
builder.Services.Configure<TimerSchedulerOptions>(builder.Configuration.GetSection(TimerSchedulerOptions.SectionName));
// Aufbewahrung beendeter Instanzen. Ohne gesetzte Frist laeuft der Dienst nicht an; der
// Default ist bewusst aus, damit ein Update keine Vorgangsdaten loescht, um die niemand bat.
builder.Services.AddOptions<InstanceRetentionOptions>()
    .Bind(builder.Configuration.GetSection(InstanceRetentionOptions.SectionName))
    .Validate(options => options.IsValid(), "Retention:FinishedInstances configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<InstanceRetentionService>();
// Reihenfolge zaehlt: erst den gespeicherten Zustand zurueckholen, dann zyklisch weiterarbeiten.
builder.Services.AddHostedService<EngineStartupService>();
builder.Services.AddHostedService<TimerSchedulerBackgroundService>();
builder.Services.AddHostedService<UserTaskDeadlineBackgroundService>();
builder.Services.AddHostedService<InstanceRetentionBackgroundService>();

// Auftraege fuer externe Worker: Vergabe und Rueckmeldung ueber die API, optional ergaenzt
// um eine Benachrichtigung an angemeldete Adressen.
builder.Services.AddSingleton(TimeProvider.System);

// Keycloak bleibt die fuehrende, ausschließlich gelesene Quelle. Der Abgleich ist opt-in;
// ohne vollstaendige sichere Konfiguration startet die aktivierte Installation nicht halb.
builder.Services.AddOptions<KeycloakDirectoryOptions>()
    .Bind(builder.Configuration.GetSection(KeycloakDirectoryOptions.SectionName))
    .Validate(options => options.IsValid(), "IdentityDirectory configuration is invalid or incomplete.")
    .ValidateOnStart();
builder.Services.AddSingleton<IIdentityDirectoryStorage>(serviceProvider =>
    serviceProvider.GetRequiredService<IStorageSystem>().IdentityDirectoryStorage);
builder.Services.AddHttpClient("flowzer-keycloak-directory", client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    .RemoveAllLoggers();
builder.Services.AddSingleton<KeycloakAdminClient>(serviceProvider => new KeycloakAdminClient(
    serviceProvider.GetRequiredService<IHttpClientFactory>().CreateClient("flowzer-keycloak-directory"),
    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<KeycloakDirectoryOptions>>(),
    serviceProvider.GetRequiredService<TimeProvider>()));
builder.Services.AddSingleton<IKeycloakAdminClient>(serviceProvider => serviceProvider.GetRequiredService<KeycloakAdminClient>());
builder.Services.AddSingleton<IKeycloakSubjectAccessReader>(serviceProvider => serviceProvider.GetRequiredService<KeycloakAdminClient>());
// Fehlende TT-Bindung schließt nur TT-Ticketnachweise mit 503; normale
// Flowzer-Installationen werden nicht zu einer TT-Einrichtung gezwungen.
builder.Services.AddSingleton(builder.Configuration.GetSection(TickyTaskTicketActionsOptions.SectionName)
    .Get<TickyTaskTicketActionsOptions>() ?? new TickyTaskTicketActionsOptions());
builder.Services.AddSingleton<ServiceTaskInitiatorAccessService>();
// Rein lesender persönlicher Betriebsnachweis: kein Resume, kein Workerstart.
// Fehlende TT-/Directory-/Rollenkonfiguration schließt den Vertrag mit 503.
builder.Services.AddSingleton<TicketActionOperatorAccessService>();
builder.Services.AddSingleton<IdentityDirectorySynchronizer>();
builder.Services.AddSingleton<IdentityDirectoryBackgroundService>();
builder.Services.AddSingleton<DirectorySubjectSelectionService>();
builder.Services.AddSingleton<DirectorySubjectResolutionContext>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<IdentityDirectoryBackgroundService>());
builder.Services.AddSingleton(builder.Configuration.GetSection(FlowzerWebhookOptions.SectionName).Get<FlowzerWebhookOptions>()
                              ?? new FlowzerWebhookOptions());
builder.Services.AddSingleton<ServiceTaskJobService>();
builder.Services.AddSingleton<ServiceTaskWebhookService>();
builder.Services.AddSingleton<ServiceTaskWebhookNotifier>();
// Keine Weiterleitungen: Ein freigegebenes Ziel koennte sonst auf eine interne Adresse
// umleiten, und die Engine wuerde ihr eigenes Netz von innen aufrufen.
builder.Services.AddHttpClient("flowzer-webhook")
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHostedService<ServiceTaskWebhookBackgroundService>();

// Mitgelieferte Konnektoren: eingebaute Worker im API-Prozess. Sie laufen ueber dieselben
// Auftragsmechanismen wie externe Worker; die Engine kennt keinen Sonderpfad fuer sie.
// Beide sind opt-in, und der E-Mail-Konnektor startet nur mit vollstaendiger Konfiguration.
builder.Services.AddOptions<FlowzerConnectorOptions>()
    .Bind(builder.Configuration.GetSection(FlowzerConnectorOptions.SectionName))
    .Validate(options => options.IsValid(), "Connectors configuration is invalid or incomplete.")
    .ValidateOnStart();
builder.Services.AddSingleton(serviceProvider =>
    serviceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FlowzerConnectorOptions>>().Value);
builder.Services.AddSingleton<ConnectorSecretResolver>();
builder.Services.AddSingleton<ConnectorDiagnosticsState>();
builder.Services.AddSingleton<ISmtpSender, MailKitSmtpSender>();
// Keine Weiterleitungen: Ein freigegebenes Ziel koennte sonst auf eine interne Adresse
// umleiten. Die Frist steht im Konnektor, damit sie je Auftrag gelten kann.
builder.Services.AddHttpClient(HttpConnector.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
    .RedactLoggedHeaders(["Authorization"]);
builder.Services.AddSingleton<IBuiltInConnector, HttpConnector>();
builder.Services.AddSingleton<IBuiltInConnector, EmailConnector>();
builder.Services.AddHostedService<BuiltInConnectorBackgroundService>();

// Eingehende Ausloeser: eine anonyme Adresse je Ausloeser, ausgewiesen durch eine Signatur.
// Ohne installationsweiten Schluessel nimmt die Installation keine an; siehe InboundTriggerOptions.
builder.Services.AddOptions<InboundTriggerOptions>()
    .Bind(builder.Configuration.GetSection(InboundTriggerOptions.SectionName))
    .Validate(options => options.IsValid(), "InboundTriggers configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddScoped<InboundTriggerService>();
builder.Services.AddScoped<InboundTriggerInvocation>();
builder.Services.AddFlowzerCors(builder.Configuration, builder.Environment);
builder.Services.AddFlowzerAuthentication(builder.Configuration);
builder.Services.AddFlowzerLimits(builder.Configuration);

// Die Uploadgrenze auch am Server selbst setzen. Die Middleware setzt sie je Anfrage; ohne
// diesen Wert bliebe fuer alles, was die Middleware nicht erreicht, das Server-Default stehen.
var configuredUploadLimit = builder.Configuration.GetSection(FlowzerUploadLimitOptions.SectionName)
    .Get<FlowzerUploadLimitOptions>() ?? new FlowzerUploadLimitOptions();
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = configuredUploadLimit.MaxUploadBytes);

// Hinter dem Gateway steht die echte Adresse des Aufrufers nur im Weiterleitungsheader.
// Ohne diese Auswertung liefe das Kontingent fuer alle anonymen Aufrufer gegen die Adresse
// des Proxys, also gegen ein gemeinsames Fenster.
builder.Services.AddFlowzerForwardedHeaders(builder.Configuration);

var app = builder.Build();

// Derselbe Host wie beim normalen Start, nur ohne Pipeline und ohne Lauschen auf einem Port:
// Options-Validierung, Ablage, Migrationsstand, Authority und Freigabelisten pruefen und den
// Prozess mit dem Ergebnis beenden (0 ok, 1 Fehler, 2 Warnungen).
if (ConfigurationCheck.IsConfigurationCheckRun(args))
{
    return await ConfigurationCheck.RunAsync(app.Services, Console.Out);
}

app.UseFlowzerForwardedHeaders();
app.UseFlowzerRequestDiagnostics();
app.UseFlowzerApiExceptionHandling();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseFlowzerCors();
// Ein zu grosser Koerper soll gar nicht erst gepuffert werden.
app.UseFlowzerUploadLimit();
app.UseFlowzerAuthentication();
// Erst nach der Authentifizierung steht fest, wer anfragt; davor liefe jedes Kontingent
// gegen dieselbe Adress-Partition.
app.UseFlowzerRateLimiting();

// TLS terminiert am Reverse Proxy / Gateway; HTTPS-Redirect bewusst nicht im Host.

app.MapControllers();

// Nur wenn ausdruecklich eingeschaltet. Der Endpunkt antwortet ohne Anmeldung und gehoert
// deshalb ausschliesslich ins Containernetz, nicht hinter das oeffentliche Gateway.
app.MapFlowzerPrometheusScrapingEndpoint();

await app.ApplyStartupMigrationsIfConfiguredAsync();

app.Run();
return 0;

public partial class Program
{
}

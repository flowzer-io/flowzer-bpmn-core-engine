using BPMN.Common;
using BPMN.HumanInteraction;
using BPMN.Process;
using BPMN.Flowzer;
using BPMN.Flowzer.Events;
using BPMN.Events;
using BPMN.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using StorageSystem.Exceptions;

using WebApiEngine.Auth;
using WebApiEngine.Ai;
using WebApiEngine.Idempotency;
using WebApiEngine.IdentityDirectory;
using WebApiEngine.Forms;
using Variables = System.Dynamic.ExpandoObject;

namespace WebApiEngine.BusinessLogic;

public partial class BpmnBusinessLogic(
    ITransactionalStorageProvider storageProvider,
    ILogger<BpmnBusinessLogic>? logger = null,
    UserTaskDeadlinePolicy? userTaskDeadlinePolicy = null,
    IAiSecretStore? aiSecretStore = null,
    AiToolRegistry? aiToolRegistry = null,
    Microsoft.Extensions.Options.IOptions<InstanceMigrationOptions>? migrationOptions = null)
{
    private readonly UserTaskDeadlinePolicy _userTaskDeadlinePolicy =
        userTaskDeadlinePolicy ?? UserTaskDeadlinePolicy.Default;
    // Die dateibasierte Ablage kennt weder Transaktionen noch Sperren. Parallele HTTP-Requests
    // und der Timer-Scheduler wuerden sonst gleichzeitig Instanz- und Subscription-Dateien
    // lesen, loeschen und schreiben (Read-Modify-Write ohne Schutz). Alle Engine-Mutationen
    // laufen deshalb nacheinander durch diese eine Sperre; reine Lesepfade der Controller
    // bleiben davon unberuehrt. Durchsatz ist fuer eine Workflow-Engine dieser Groesse
    // unkritisch, verlorene Statuswechsel waeren es nicht.
    private readonly SemaphoreSlim _engineMutationLock = new(1, 1);

    /// <summary>
    /// Führt eine mit Engine-Abschluss und Timerläufen serialisierte Nebenmutation aus.
    /// PostgreSQL-Adapter ergänzen dies durch Datenbanklocks für mehrere API-Prozesse.
    /// </summary>
    internal async Task<T> ExecuteUserTaskMutationAsync<T>(
        Func<ITransactionalStorage, Task<T>> mutation,
        CancellationToken cancellationToken = default)
    {
        await _engineMutationLock.WaitAsync(cancellationToken);
        try
        {
            using var storage = storageProvider.GetTransactionalStorage();
            var result = await mutation(storage);
            storage.CommitChanges();
            return result;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Stellt die persistierten Timer wieder her und holt ueberfaellige Faelligkeiten nach.
    /// Wird beim Hochlauf vom <see cref="Background.EngineStartupService"/> aufgerufen.
    /// </summary>
    public async Task LoadAsync(bool enableTimerAutomation = true, CancellationToken cancellationToken = default)
    {
        if (!enableTimerAutomation)
        {
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await RestoreInstanceTimerSubscriptions();

        // Zwischen den beiden Schritten liegt der teure Teil; ein Abbruch beim Herunterfahren
        // soll spaetestens hier greifen, statt die Faelligkeiten noch durchzuarbeiten.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await HandleTime(DateTime.UtcNow);
        }
        catch (TimerProcessingException exception)
        {
            // Die API samt Betriebsdiagnose muss zur Reparatur erreichbar bleiben.
            // Der unmittelbar folgende Scheduler-Tick meldet den Fehler als Faulted.
            (logger ?? NullLogger<BpmnBusinessLogic>.Instance).LogError(exception,
                "Timer startup recovery encountered failed subscriptions; the scheduler will report them.");
        }
    }

    public async Task DeployDefinition(BpmnDefinition definition)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            // Die Engine-Sperre gilt nur im eigenen Prozess. Deployt ein zweiter API-Prozess
            // denselben Workflow, lesen sonst beide dieselbe deployte Version, schalten sie ab
            // und aktivieren danach jeder die eigene — zwei aktive Versionen.
            await storageSystem.DefinitionStorage.LockForDefinitionChange(definition.DefinitionId);

            var xmlData = await storageSystem.DefinitionStorage.GetBinary(definition.Id);
            // Dieser zweite Check schützt auch interne Deploy-Aufrufer, die den HTTP-Upload
            // umgehen. Bereits laufende Versionen werden dabei nie erneut validiert.
            BpmnCapabilityMatrix.ValidateForDeployment(xmlData);
            var model = ModelParser.ParseModel(xmlData);
            var userTasks = model.GetProcesses().SelectMany(AlleFlowElemente).OfType<UserTask>().ToArray();
            DirectorySnapshot? directorySnapshot = null;
            if (userTasks.Any(task => task.FlowzerAssignmentMode == UserTaskAssignmentMode.Directory))
            {
                try
                {
                    directorySnapshot = await storageSystem.IdentityDirectoryStorage.GetActiveSnapshot();
                }
                catch (NotSupportedException)
                {
                    // Der Validator liefert den stabilen fachlichen Fehlervertrag auch für
                    // ältere Storage-Adapter ohne Verzeichnisunterstützung.
                }
            }
            DirectoryTaskAssignmentValidator.Validate(userTasks, directorySnapshot);

            // Nur neue Versionen dürfen auflösen. Ein alter Aufrufer kann eine bereits
            // gebundene Version nicht durch einen fehlenden/stalen Snapshot neu binden.
            var storedDefinition = await storageSystem.DefinitionStorage.GetDefinitionById(definition.Id);
            var aiTasks = model.GetProcesses()
                .SelectMany(process => AlleFlowElemente(process))
                .OfType<BPMN.Activities.ServiceTask>()
                .Where(task => task.FlowzerAiTask is not null)
                .ToArray();
            if (storedDefinition.AiTaskBindings is null
                && aiTasks.Length > 0
                && (storedDefinition.IsActive || storedDefinition.DeployedOn.HasValue))
                throw new InvalidOperationException(
                    "The historical workflow has no verified AI task bindings. Deploy a new workflow version.");
            definition.AiTaskBindings = storedDefinition.AiTaskBindings
                ?? await AiTaskDeploymentValidator.BindAsync(
                    aiTasks,
                    storageSystem.AiConnectionStorage,
                    aiSecretStore,
                    aiToolRegistry);
            AiTaskDeploymentValidator.ValidateBindings(aiTasks, definition.AiTaskBindings, aiToolRegistry);

            if (storedDefinition.FormBindings is null && (storedDefinition.IsActive || storedDefinition.DeployedOn.HasValue))
                throw new InvalidOperationException("The historical workflow has no verified form bindings. Deploy a new workflow version.");
            definition.FormBindings = storedDefinition.FormBindings ?? await new FormKeyResolver(storageSystem).BindAsync(
                model.GetProcesses().SelectMany(AlleFlowElemente).OfType<UserTask>().Select(task => task.Implementation)
                    .Concat(model.GetProcesses().SelectMany(process => process.FlowElements).OfType<StartEvent>().Select(start => start.FlowzerFormKey)),
                definition.Id);

            var boundContracts = definition.FormBindings.Values
                .Select(binding => FormContractCompiler.Compile(binding.FormData))
                .ToArray();
            if (directorySnapshot is null
                && boundContracts.Any(contract => contract.Fields.Any(field => field.SubjectSelection is not null)))
            {
                try { directorySnapshot = await storageSystem.IdentityDirectoryStorage.GetActiveSnapshot(); }
                catch (NotSupportedException) { /* Validator liefert den stabilen Fachfehler. */ }
            }
            FormKeyResolver.ValidateBindings(definition.FormBindings, directorySnapshot);

            // Profil-4-Aktionen sind im ersten Slice bewusst Human-Task-spezifisch. Ein
            // identisches Formular an einem Startereignis würde sonst ohne Aktions-ID erst
            // zur Laufzeit scheitern und Autoren eine nicht startbare Version veröffentlichen lassen.
            var startFormKeys = model.GetProcesses()
                .SelectMany(process => process.FlowElements)
                .OfType<StartEvent>()
                .Select(start => start.FlowzerFormKey?.Trim())
                .Where(key => !string.IsNullOrWhiteSpace(key));
            foreach (var startFormKey in startFormKeys)
            {
                if (definition.FormBindings.TryGetValue(startFormKey!, out var binding)
                    && FormContractCompiler.Compile(binding.FormData).Actions.Count > 0)
                    throw new FormContractException("action.start_form");
            }

            await UndeployDefinition(definition, storageSystem);

            foreach (var process in model.GetProcesses())
            {
                var pe = new ProcessEngine(process);
                await SaveSubscriptions(storageSystem, pe, definition.DefinitionId, definition.Id, process.Id);
            }


            var deployedDefiniton = await storageSystem.DefinitionStorage.GetDeployedDefinition(definition.DefinitionId);
            if (deployedDefiniton != null)
            {
                deployedDefiniton.IsActive = false;
                await storageSystem.DefinitionStorage.StoreDefinition(deployedDefiniton);
            }

            definition.IsActive = true;
            definition.DeployedOn = DateTime.UtcNow;
            await storageSystem.DefinitionStorage.StoreDefinition(definition);

            storageSystem.CommitChanges();

        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    private async Task UndeployDefinition(BpmnDefinition definition, ITransactionalStorage storageSystem)
    {
        await DeleteExistingSubscriptions(storageSystem, definition.DefinitionId);
    }

    /// <summary>
    /// Entfernt einen Workflow vollstaendig: Startanmeldungen (Nachrichten, Signale, Timer,
    /// User-Tasks ohne Instanzbezug), beendete Instanzen samt ihrer Anmeldungen und Auftraege,
    /// den Katalogeintrag, alle Versionen und deren BPMN-XML.
    ///
    /// Bewusst hier und nicht im Controller: Der Schritt laeuft unter derselben Sperre wie der
    /// Instanzstart. Sonst koennte zwischen der Pruefung auf laufende Instanzen und dem
    /// Loeschen noch eine Instanz starten — und stuende danach ohne ihre Definition da.
    /// Ueber die transaktionale Ablage ist das Loeschen bei PostgreSQL ausserdem ganz oder
    /// gar nicht; ein Abbruch mittendrin laesst keinen halben Katalog zurueck.
    /// </summary>
    /// <returns>Die Anzahl laufender Instanzen. Groesser als null heisst: nichts geloescht.</returns>
    public async Task<int> DeleteDefinition(string relatedDefinitionId)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            var activeInstances = (await storageSystem.InstanceStorage.GetAllActiveInstances())
                .Count(instance => instance.metaDefinitionId == relatedDefinitionId);
            if (activeInstances > 0)
            {
                return activeInstances;
            }

            var versions = (await storageSystem.DefinitionStorage.GetAllDefinitions())
                .Where(definition => definition.DefinitionId == relatedDefinitionId)
                .ToArray();

            // Beendete Instanzen gehen mit. Blieben sie liegen, stuenden sie danach ohne
            // Definition in der Liste: ohne Namen, ohne abrufbares Diagramm, und ihre
            // Auftraege und Anmeldungen haetten niemanden mehr, der sie aufraeumt.
            var finishedInstances = (await storageSystem.InstanceStorage.GetAllInstances())
                .Where(instance => instance.metaDefinitionId == relatedDefinitionId)
                .ToArray();

            foreach (var instance in finishedInstances)
            {
                await storageSystem.SubscriptionStorage.RemoveProcessMessageSubscriptionsByProcessInstanceId(instance.InstanceId);
                storageSystem.SubscriptionStorage.RemoveProcessSingalSubscriptionsByProcessInstanceId(instance.InstanceId);
                storageSystem.SubscriptionStorage.RemoveAllUserTaskSubscriptionsByInstanceId(instance.InstanceId);
                await storageSystem.SubscriptionStorage.RemoveProcessTimerSubscriptionsByProcessInstanceId(instance.InstanceId);
                await storageSystem.ServiceTaskStorage.RemoveJobsByInstanceId(instance.InstanceId);
                await storageSystem.InstanceStorage.DeleteInstance(instance.InstanceId);
            }

            await DeleteExistingSubscriptions(storageSystem, relatedDefinitionId);

            // Versionen zuerst, der Katalogeintrag zuletzt. Die Dateiablage kennt keine
            // Transaktion: Bricht es dazwischen ab, bleibt ein Eintrag ohne Versionen stehen —
            // sichtbar, harmlos und ein zweiter Aufruf raeumt ihn ab. Andersherum lieferte der
            // zweite Aufruf 404, waehrend Version und XML unerreichbar liegen blieben.
            foreach (var version in versions)
            {
                await storageSystem.DefinitionStorage.DeleteBinary(version.Id);
                await storageSystem.DefinitionStorage.DeleteDefinition(version.Id);
            }

            await storageSystem.DefinitionStorage.DeleteMetaDefinition(relatedDefinitionId);

            storageSystem.CommitChanges();
            return 0;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    private async Task DeleteExistingSubscriptions(ITransactionalStorage storageSystem, string relatedDefinitionId)
    {
        await storageSystem.SubscriptionStorage.RemoveAllProcessMessageSubscriptionsWithNoInstancedId(relatedDefinitionId);
        await storageSystem.SubscriptionStorage.RemoveAllProcessSignalSubscriptionsWithNoInstanceId(relatedDefinitionId);
        await storageSystem.SubscriptionStorage.RemoveAllUserTaskSubscriptionsWithNoInstanceId(relatedDefinitionId);
        await storageSystem.SubscriptionStorage.RemoveAllProcessTimerSubscriptionsWithNoInstanceId(relatedDefinitionId);
    }


    private async Task SaveSubscriptions(IStorageSystem storageSystem, ICatchHandler catchHandler, string relatedDefinitionId, Guid definitionId, string processId, Guid? processInstanceId = null, IReadOnlySet<Guid>? movedTaskTokenIds = null)
    {
        await SaveCatchMessages(storageSystem, catchHandler, relatedDefinitionId, definitionId, processId, processInstanceId);
        SaveActiveSignals(storageSystem, catchHandler, relatedDefinitionId, definitionId, processId, processInstanceId);
        await SaveUserTasks(storageSystem, catchHandler, relatedDefinitionId, definitionId, processId, processInstanceId, movedTaskTokenIds);
        await SaveServiceTasks(storageSystem, catchHandler, relatedDefinitionId, definitionId, processId, processInstanceId);
        await SaveActiveTimers(storageSystem, catchHandler, relatedDefinitionId, definitionId, processId, processInstanceId);
    }

    /// <summary>
    /// Legt fuer jeden wartenden Service-Task einen Auftrag an, den ein externer Worker holen
    /// kann. Bereits vergebene Auftraege derselben Instanz behalten ihren Zustand: Ein Worker,
    /// der gerade arbeitet, darf seine Sperre nicht durch einen Zwischenstand verlieren.
    /// </summary>
    private async Task SaveServiceTasks(IStorageSystem storageSystem, ICatchHandler catchHandler, string metaDefinitionId,
        Guid definitionId, string processId, Guid? processInstanceId)
    {
        if (processInstanceId is null)
        {
            return;
        }

        // Auftraege entstehen nicht mehr nur an Service-Tasks: Ein Send-Task oder ein sendendes
        // Nachrichtenereignis mit Auftragstyp wartet genauso auf einen Worker.
        var activeTokens = catchHandler.ActiveServiceTasks().ToArray();
        var normalTokens = activeTokens
            .Where(token => token.CurrentFlowNode is not BPMN.Activities.ServiceTask { FlowzerAiTask: not null })
            .ToArray();
        var aiTokens = activeTokens
            .Where(token => token.CurrentFlowNode is BPMN.Activities.ServiceTask { FlowzerAiTask: not null })
            .ToArray();
        var existing = (await storageSystem.ServiceTaskStorage.GetJobs())
            .Where(job => job.ProcessInstanceId == processInstanceId.Value)
            .ToList();

        // Auftraege zu Tokens, die nicht mehr warten, sind erledigt oder abgebrochen.
        // KI-Tasks gehoeren nie in die externe Worker-Warteschlange.
        var activeTokenIds = normalTokens.Select(token => token.Id).ToHashSet();
        foreach (var obsolete in existing.Where(job => !activeTokenIds.Contains(job.TokenId)))
        {
            await storageSystem.ServiceTaskStorage.RemoveJob(obsolete.Id);
        }

        // Die Prozessvariablen liegen am Prozess-Token, nicht am Token des Service-Tasks.
        // Ohne sie bekaeme der Worker einen leeren Auftrag und wuesste nicht, worueber er
        // entscheiden soll — eine Vertretungspruefung ohne den Namen der Vertretung.
        // Erst hier ermittelt, weil MasterToken genau ein Wurzel-Token verlangt: Ein Prozess
        // ganz ohne wartende Service-Tasks soll daran nicht scheitern.
        var processVariables = new Lazy<Variables?>(() => catchHandler is InstanceEngine engine
            ? engine.MasterToken.Variables
            : null);

        foreach (var token in normalTokens)
        {
            if (existing.Any(job => job.TokenId == token.Id))
            {
                continue;
            }

            var workerTask = (IFlowzerWorkerTask)token.CurrentFlowNode!;
            await storageSystem.ServiceTaskStorage.SaveJob(new ServiceTaskJob
            {
                Id = Guid.NewGuid(),
                Type = workerTask.Implementation,
                Name = token.CurrentFlowNode!.Name,
                TokenId = token.Id,
                FlowNodeId = token.CurrentFlowNode!.Id,
                ProcessInstanceId = processInstanceId.Value,
                MetaDefinitionId = metaDefinitionId,
                DefinitionId = definitionId,
                ProcessId = processId,
                // Ein Modell ohne Angabe bekommt einen Versuch; sonst waere der Auftrag von
                // Anfang an unbearbeitbar.
                Retries = workerTask.FlowzerRetries > 0 ? workerTask.FlowzerRetries : 1,
                Variables = SelectJobVariables(processVariables.Value, token.Variables)
            });
        }

        var persistedAiTokens = catchHandler is InstanceEngine instanceEngine
            ? instanceEngine.Tokens
                .Where(token => token.CurrentFlowNode is BPMN.Activities.ServiceTask { FlowzerAiTask: not null })
                .ToArray()
            : aiTokens;
        if (persistedAiTokens.Length == 0)
        {
            return;
        }

        var deployedDefinition = await storageSystem.DefinitionStorage.GetDefinitionById(definitionId);
        if (deployedDefinition.AiTaskBindings is null)
            throw new InvalidDataException("The deployed workflow has no verified AI task bindings.");

        foreach (var token in aiTokens)
        {
            var task = (BPMN.Activities.ServiceTask)token.CurrentFlowNode!;
            var contract = task.FlowzerAiTask!;
            if (!deployedDefinition.AiTaskBindings.TryGetValue(task.Id, out var binding)
                || binding.ConnectionId != contract.ConnectionId)
                throw new InvalidDataException("The deployed AI task binding is inconsistent.");
            if (token.Variables is null)
                throw new InvalidDataException("The AI task has no mapped input variables.");

            var nowUtc = DateTime.UtcNow;
            var run = new AiRun
            {
                Id = Guid.NewGuid(),
                ProcessInstanceId = processInstanceId.Value,
                TokenId = token.Id,
                FlowNodeId = task.Id,
                MetaDefinitionId = metaDefinitionId,
                DefinitionId = definitionId,
                ProcessId = processId,
                ConnectionId = binding.ConnectionId,
                ConnectionRevision = binding.ConnectionRevision,
                Model = binding.Model,
                InstructionVersion = contract.InstructionVersion,
                Instruction = contract.Instruction,
                InputsJson = JsonConvert.SerializeObject(token.Variables, Formatting.None),
                ResultSchema = contract.ResultSchema,
                MaxInputTokens = contract.MaxInputTokens,
                MaxOutputTokens = contract.MaxOutputTokens,
                TimeoutSeconds = contract.TimeoutSeconds,
                MaximumAttempts = task.FlowzerRetries > 0 ? task.FlowzerRetries : 1,
                Status = AiRunStatus.Pending,
                Attempt = 0,
                Revision = 1,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            var created = await storageSystem.AiRunStorage.TryCreate(run);
            if (created.Status == AiRunWriteStatus.Written)
            {
                continue;
            }

            if (created.Status != AiRunWriteStatus.Conflict
                || created.Current is null
                || !SameAiRunSnapshot(created.Current, run))
                throw new InvalidDataException("The persisted AI run does not match its active token.");
        }

        // Ein gerade erfolgreich angewendetes Ergebnis besitzt hier bereits einen Completed-
        // Token, waehrend sein Lauf noch in derselben Transaktion auf Completed gesetzt wird.
        // Dieser Token bleibt deshalb geschuetzt. Terminierte/fehlgeschlagene Tokens entziehen
        // dagegen auch einer laufenden Providerlease die Schreibberechtigung.
        var protectedAiTokenIds = persistedAiTokens
            .Where(token => token.State is FlowNodeState.Active or FlowNodeState.Completed)
            .Select(token => token.Id)
            .ToArray();
        await storageSystem.AiRunStorage.CancelObsoleteRuns(
            processInstanceId.Value,
            protectedAiTokenIds,
            DateTime.UtcNow);
    }

    internal static bool SameAiRunSnapshot(AiRun current, AiRun expected) =>
        current.ProcessInstanceId == expected.ProcessInstanceId
        && current.TokenId == expected.TokenId
        && current.FlowNodeId == expected.FlowNodeId
        && current.MetaDefinitionId == expected.MetaDefinitionId
        && current.DefinitionId == expected.DefinitionId
        && current.ProcessId == expected.ProcessId
        && current.ConnectionId == expected.ConnectionId
        && current.ConnectionRevision == expected.ConnectionRevision
        && current.Model == expected.Model
        && current.InstructionVersion == expected.InstructionVersion
        && current.Instruction == expected.Instruction
        && SameJsonValue(current.InputsJson, expected.InputsJson)
        && current.ResultSchema == expected.ResultSchema
        && current.MaxInputTokens == expected.MaxInputTokens
        && current.MaxOutputTokens == expected.MaxOutputTokens
        && current.TimeoutSeconds == expected.TimeoutSeconds
        && current.MaximumAttempts == expected.MaximumAttempts;

    private static bool SameJsonValue(string current, string expected)
    {
        try
        {
            return JToken.DeepEquals(JToken.Parse(current), JToken.Parse(expected));
        }
        catch (JsonReaderException)
        {
            // Ungültige Snapshots werden nicht als kompatibel akzeptiert. Der Aufrufer
            // behandelt dies als Persistenzkonflikt statt mit einem Lauf fortzufahren,
            // dessen deklarierte Eingaben nicht mehr sicher vergleichbar sind.
            return false;
        }
    }

    /// <summary>
    /// Bestimmt, was ein externer Worker im Auftrag zu sehen bekommt.
    ///
    /// Deklariert der Service-Task Eingaben (<c>zeebe:ioMapping</c>), stehen genau diese im
    /// Token — dann bekommt der Worker genau sie und sonst nichts. Das ist der Weg, einem
    /// fremden Dienst nur das Noetige zu geben. Ohne Deklaration bekommt er die
    /// Prozessvariablen; ohne sie wuesste er nicht, worueber er entscheiden soll.
    /// </summary>
    private static Variables? SelectJobVariables(Variables? processVariables, Variables? tokenVariables)
    {
        return tokenVariables ?? processVariables;
    }

    private async Task SaveCatchMessages(IStorageSystem storageSystem, ICatchHandler catchHandler, string relatedDefinitionId,
        Guid definitionId, string processId, Guid? processInstanceId)
    {
        if (processInstanceId != null) //if there are already stored catch messages subscriptions for this instance, remove them
            await storageSystem.SubscriptionStorage.RemoveProcessMessageSubscriptionsByProcessInstanceId(processInstanceId.Value);

        foreach (var activeCatchMessage in catchHandler.ActiveCatchMessages)
        {
            await storageSystem.SubscriptionStorage.AddMessageSubscription(
                new MessageSubscription(
                    activeCatchMessage,
                    processId,
                    relatedDefinitionId,
                    definitionId,
                    processInstanceId
                ));
        }
    }

    private void SaveActiveSignals(IStorageSystem storageSystem, ICatchHandler catchHandler, string relatedDefinitionId, Guid definitionId,
        string processId, Guid? processInstanceId)
    {
        if (processInstanceId != null) //if there are already stored signals subscriptions for this instance, remove them
            storageSystem.SubscriptionStorage.RemoveProcessSingalSubscriptionsByProcessInstanceId(processInstanceId.Value);


        foreach (var activeSignal in catchHandler.ActiveCatchSignals)
        {
            storageSystem.SubscriptionStorage.AddSignalSubscription(
                new SignalSubscription(
                    activeSignal,
                    processId,
                    relatedDefinitionId,
                    definitionId,
                    processInstanceId
                ));
        }
    }

    private async Task SaveActiveTimers(IStorageSystem storageSystem, ICatchHandler catchHandler, string relatedDefinitionId, Guid definitionId,
        string processId, Guid? processInstanceId)
    {
        if (processInstanceId != null)
        {
            await storageSystem.SubscriptionStorage.RemoveProcessTimerSubscriptionsByProcessInstanceId(processInstanceId.Value);
        }

        foreach (var activeTimer in catchHandler.ActiveTimerSubscriptions)
        {
            await storageSystem.SubscriptionStorage.AddTimerSubscription(new TimerSubscription
            {
                DueAt = activeTimer.DueAt,
                FlowNodeId = activeTimer.FlowNodeId,
                Kind = activeTimer.Kind,
                ProcessId = processId,
                RelatedDefinitionId = relatedDefinitionId,
                DefinitionId = definitionId,
                ProcessInstanceId = processInstanceId,
                TokenId = activeTimer.TokenId,
                RemainingOccurrences = activeTimer.RemainingOccurrences
            });
        }
    }

    public async Task<int> HandleTime(DateTime time)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            // Uebernehmen statt nur lesen: Die Ablage haelt die faelligen Start-Timer bis zum
            // Commit exklusiv, damit ein zweiter API-Prozess dieselbe Faelligkeit nicht
            // ein zweites Mal in eine Instanz ueberfuehrt.
            var dueTimers = await storageSystem.SubscriptionStorage.ClaimDueTimerSubscriptions(time);

            var processedTimers = 0;
            var failures = new List<Exception>();

            foreach (var dueStartTimer in dueTimers.Where(subscription => subscription.ProcessInstanceId == null))
            {
                try
                {
                    processedTimers += await HandleStartTimer(storageSystem, dueStartTimer, time);
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                    (logger ?? NullLogger<BpmnBusinessLogic>.Instance).LogError(
                        exception,
                        "Processing start timer subscription {TimerSubscriptionId} for definition {DefinitionId} failed.",
                        dueStartTimer.Id,
                        dueStartTimer.DefinitionId);
                }
            }

            foreach (var dueInstanceTimerGroup in dueTimers
                         .Where(subscription => subscription.ProcessInstanceId != null)
                         .GroupBy(subscription => subscription.ProcessInstanceId!.Value)
                         .OrderBy(group => group.Key))
            {
                try
                {
                    await HandleInstanceTimers(storageSystem, dueInstanceTimerGroup.Key, time);
                    processedTimers += dueInstanceTimerGroup.Count();
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                    (logger ?? NullLogger<BpmnBusinessLogic>.Instance).LogError(
                        exception,
                        "Processing due timer subscriptions for instance {InstanceId} failed.",
                        dueInstanceTimerGroup.Key);
                }
            }

            if (processedTimers > 0)
            {
                storageSystem.CommitChanges();
            }

            // Ein erfolgreicher Poll ist noch keine erfolgreiche Verarbeitung.
            // Gespeicherte Erfolge bleiben erhalten; Fehler müssen die Diagnose erreichen,
            // damit ein überfälliger Timer nicht hinter einem Healthy-Tick verschwindet.
            if (failures.Count > 0)
                throw new TimerProcessingException(failures);

            return processedTimers;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }


    public async Task<InstanceEngine> HandleMessage(Message message)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            var messageSubscription =
                (await storageSystem.SubscriptionStorage
                    .GetMessageSubscription(message.Name, message.CorrelationKey, message.InstanceId))
                .FirstOrDefault();

            if (messageSubscription is null)
                throw new ArgumentException($"No process instance is waiting for a message with the name \"{message.Name}\" and correlation key \"{message.CorrelationKey}\" and instanceId {message.InstanceId}.");

            InstanceEngine instance;
            if (messageSubscription.ProcessInstanceId != null) //the message is for a specific instance, so load the instance
            {
                var instanceId = messageSubscription.ProcessInstanceId.Value;
                await storageSystem.InstanceStorage.LockForMutation(instanceId);
                // Nach einem möglichen Warten unter der Instanzsperre erneut lesen. Eine
                // konkurrierende Mutation darf keine inzwischen entfernte Subscription beleben.
                var selectedSubscription = messageSubscription;
                messageSubscription = (await storageSystem.SubscriptionStorage
                        .GetMessageSubscription(message.Name, message.CorrelationKey, message.InstanceId))
                    .FirstOrDefault(candidate => candidate == selectedSubscription)
                    ?? throw new ArgumentException("The selected message subscription is no longer active.");
                var processInstance = await storageSystem.InstanceStorage.GetProcessInstance(instanceId);
                instance = new InstanceEngine(processInstance.Tokens);
                instance.InstanceId = instanceId;
                instance.HandleMessage(message);
            }
            else //the message is for a new instance, so create a new one
            {
                var xmlData = await storageSystem.DefinitionStorage.GetBinary(messageSubscription.DefinitionId);
                var model = ModelParser.ParseModel(xmlData);

                var process = model.GetProcesses().FirstOrDefault(x => x.Id == messageSubscription.ProcessId);
                if (process == null)
                    throw new FileNotFoundException($"No process with the id \"{messageSubscription.ProcessId}\" was found in the definition with the id \"{messageSubscription.DefinitionId}\".");

                instance = StartProcessByMessage(messageSubscription.DefinitionId, messageSubscription.RelatedDefinitionId, process, message);

            }

            await SaveInstance(storageSystem, instance, messageSubscription.RelatedDefinitionId, messageSubscription.DefinitionId, messageSubscription.ProcessId);
            storageSystem.CommitChanges();

            return instance;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Uebernimmt das Ergebnis eines externen Workers und fuehrt den Token weiter.
    /// Laeuft wie jede andere Zustandsaenderung unter der Engine-Sperre.
    /// </summary>
    public async Task<InstanceEngine> CompleteServiceTaskJob(ServiceTaskJob job, Variables? result, Guid userId)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            await storageSystem.InstanceStorage.LockForMutation(job.ProcessInstanceId);

            await RequireUnchangedLease(storageSystem, job);

            var processInstance = await storageSystem.InstanceStorage.GetProcessInstance(job.ProcessInstanceId);
            var instance = new InstanceEngine(processInstance.Tokens);
            instance.InstanceId = job.ProcessInstanceId;

            var activeToken = instance.GetActiveServiceTasks().SingleOrDefault(token => token.Id == job.TokenId);
            if (activeToken is null)
            {
                throw new ArgumentException(
                    $"The service task token \"{job.TokenId}\" is not active for process instance \"{job.ProcessInstanceId}\".",
                    nameof(job));
            }

            instance.HandleTaskResult(activeToken.Id, result, userId);
            await storageSystem.ServiceTaskStorage.RemoveJob(job.Id);
            await SaveInstance(storageSystem, instance, processInstance.metaDefinitionId, processInstance.DefinitionId, processInstance.ProcessId);
            storageSystem.CommitChanges();

            return instance;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Die Besitzpruefung des Aufrufers liegt vor der Instanzsperre; die Engine-Sperre gilt nur
    /// im eigenen Prozess. Der Auftrag wird deshalb unter der Instanzsperre erneut gelesen: Hat
    /// ihn ein zweiter API-Prozess inzwischen abgeschlossen, neu vergeben oder als gescheitert
    /// zurueckgestellt, gewinnt dieser Aufruf nicht — sonst liefe der Service-Task-Seiteneffekt
    /// zweimal oder der Auftrag stuende nach dem Abschluss wieder in der Warteschlange.
    /// </summary>
    private static async Task RequireUnchangedLease(IStorageSystem storageSystem, ServiceTaskJob job)
    {
        var storedJob = await storageSystem.ServiceTaskStorage.GetJob(job.Id);
        if (storedJob is null
            || !string.Equals(storedJob.LockedBy, job.LockedBy, StringComparison.Ordinal)
            || storedJob.LockedUntil != job.LockedUntil)
        {
            throw new ServiceTaskLeaseLostException(job.Id);
        }
    }

    /// <summary>
    /// Nimmt einen fachlichen Fehler eines Workers entgegen und loest ihn auf BPMN-Ebene auf:
    /// Ein Error-Boundary am Service-Task oder an einem umschliessenden Subprozess faengt ihn,
    /// sonst endet die Instanz als gescheitert.
    ///
    /// Der Auftrag ist damit abgeschlossen. Er traegt vor dem Weiterlaufen Code und Meldung in
    /// <see cref="ServiceTaskJob.LastErrorMessage"/> und wird nie wieder vergeben; mit dem nicht
    /// mehr wartenden Service-Task raeumt ihn derselbe Pfad ab, der auch einen erledigten
    /// Auftrag entfernt.
    /// </summary>
    public async Task<InstanceEngine> ThrowServiceTaskJobError(
        ServiceTaskJob job,
        string errorCode,
        string? errorMessage,
        Variables? variables)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);

        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            await storageSystem.InstanceStorage.LockForMutation(job.ProcessInstanceId);
            await RequireUnchangedLease(storageSystem, job);

            var processInstance = await storageSystem.InstanceStorage.GetProcessInstance(job.ProcessInstanceId);
            var instance = new InstanceEngine(processInstance.Tokens);
            instance.InstanceId = job.ProcessInstanceId;

            var activeToken = instance.GetActiveServiceTasks().SingleOrDefault(token => token.Id == job.TokenId);
            if (activeToken is null)
            {
                throw new ArgumentException(
                    $"The service task token \"{job.TokenId}\" is not active for process instance \"{job.ProcessInstanceId}\".",
                    nameof(job));
            }

            job.LastErrorMessage = string.IsNullOrWhiteSpace(errorMessage) ? errorCode : $"{errorCode}: {errorMessage}";
            job.Retries = 0;
            job.LockedBy = null;
            job.LockedUntil = null;
            job.RetryAt = null;
            await storageSystem.ServiceTaskStorage.SaveJob(job);

            instance.ThrowBpmnError(activeToken.Id, errorCode, errorMessage, variables);
            await SaveInstance(storageSystem, instance, processInstance.metaDefinitionId, processInstance.DefinitionId, processInstance.ProcessId);
            storageSystem.CommitChanges();

            return instance;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Gibt einen liegen gebliebenen Auftrag wieder frei — die Betriebsantwort auf eine Stoerung.
    ///
    /// Vorbedingung, Korrektur und Schreiben liegen bewusst hier und nicht beim Aufrufer: Der
    /// Auftrag wird unter der Engine-Sperre und der Zeilensperre der Instanz neu gelesen. Eine
    /// ausserhalb gepruefte Vorbedingung waere schon wieder falsch, wenn zwischen Pruefung und
    /// Schreiben ein Worker den Auftrag uebernimmt; er bekaeme dann seine Versuche unter der
    /// Hand zurueckgesetzt.
    ///
    /// <paramref name="corrections"/> werden in die vorhandenen Eingaben hineingemischt: Der
    /// Betrieb korrigiert einzelne Werte, er schreibt den Auftrag nicht neu. Die bisherige
    /// Fehlermeldung bleibt als Verlauf stehen.
    /// </summary>
    public async Task<JobRetryResult> RetryServiceTaskJob(
        Guid jobId,
        int retries,
        Variables? corrections,
        Guid userId,
        DateTime now)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            var job = await storageSystem.ServiceTaskStorage.GetJob(jobId);
            if (job is null)
            {
                return JobRetryResult.NotFound;
            }

            await storageSystem.InstanceStorage.LockForMutation(job.ProcessInstanceId);

            // Nach der Zeilensperre noch einmal lesen: Zwischen dem ersten Lesen und der Sperre
            // kann derselbe Auftrag abgeschlossen oder uebernommen worden sein.
            job = await storageSystem.ServiceTaskStorage.GetJob(jobId);
            if (job is null)
            {
                return JobRetryResult.NotFound;
            }

            if (job.LockedUntil is { } lockedUntil && lockedUntil > now)
            {
                return JobRetryResult.StillLocked;
            }

            if (job.Retries > 0)
            {
                return JobRetryResult.NotExhausted;
            }

            var processInstance = await storageSystem.InstanceStorage.GetProcessInstance(job.ProcessInstanceId);
            var instance = new InstanceEngine(processInstance.Tokens) { InstanceId = job.ProcessInstanceId };
            if (instance.GetActiveServiceTasks().All(token => token.Id != job.TokenId))
            {
                // Der Auftrag ist verwaist: Sein Token wartet nicht mehr. Ihn freizugeben, wuerde
                // einem Worker Arbeit geben, deren Ergebnis niemand mehr annimmt.
                return JobRetryResult.NotFound;
            }

            var correctedKeys = MergeJobVariables(job, corrections);

            job.Retries = retries;
            job.RetryAt = null;
            job.LockedBy = null;
            job.LockedUntil = null;
            job.RetryHistory.Add(new ServiceTaskJobRetry
            {
                At = now,
                By = userId,
                Retries = retries,
                CorrectedKeys = correctedKeys
            });

            await storageSystem.ServiceTaskStorage.SaveJob(job);
            storageSystem.CommitChanges();

            return JobRetryResult.Ok;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Mischt die Korrekturen in die Eingaben des Auftrags und liefert die ueberschriebenen
    /// Schluessel alphabetisch. Hineingemischt statt ersetzt: Ein Auftrag traegt die gebundenen
    /// Eingaben seines Schritts, und der Betrieb korrigiert daran einen Wert — er kennt die
    /// uebrigen nicht zwingend und darf sie nicht versehentlich entfernen.
    /// </summary>
    private static List<string> MergeJobVariables(ServiceTaskJob job, Variables? corrections)
    {
        if (corrections is null)
        {
            return [];
        }

        job.Variables ??= new Variables();
        var target = (IDictionary<string, object?>)job.Variables;
        var correctedKeys = new List<string>();
        foreach (var entry in (IDictionary<string, object?>)corrections)
        {
            target[entry.Key] = entry.Value;
            correctedKeys.Add(entry.Key);
        }

        correctedKeys.Sort(StringComparer.Ordinal);
        return correctedKeys;
    }

    /// <summary>
    /// Bricht eine laufende Instanz ab: aktive und wartende Tokens werden terminiert, offene
    /// Subscriptions entfernt. Bereits beendete Instanzen sind ein Zustandskonflikt.
    /// Eine BPMN-Kompensation bereits ausgefuehrter Aktivitaeten findet nicht statt.
    /// </summary>
    public Task<ProcessInstanceInfo> CancelInstance(Guid instanceId) =>
        CancelInstanceCore(instanceId, withdrawingUser: null);

    /// <summary>
    /// Loescht eine beendete Instanz samt allem, was an ihr haengt — von Hand ausgeloest ueber
    /// <c>DELETE /instance/{id}</c>.
    ///
    /// Laeuft unter derselben Sperre wie Start, Abbruch und Timerlauf. Ohne sie koennte zwischen
    /// der Pruefung „ist beendet" und dem Loeschen noch ein Statuswechsel dazwischenkommen, und
    /// eine wieder angelaufene Instanz waere weg.
    /// </summary>
    /// <returns>
    /// <see cref="DeleteInstanceOutcome.Deleted"/>, wenn geloescht wurde;
    /// <see cref="DeleteInstanceOutcome.NotFound"/> bei unbekannter Kennung;
    /// <see cref="DeleteInstanceOutcome.StillRunning"/>, wenn die Instanz noch laeuft.
    /// </returns>
    public async Task<DeleteInstanceOutcome> DeleteInstance(Guid instanceId)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();
            await storageSystem.InstanceStorage.LockForMutation(instanceId);

            ProcessInstanceInfo processInstance;
            try
            {
                processInstance = await storageSystem.InstanceStorage.GetProcessInstance(instanceId);
            }
            catch (FileNotFoundException)
            {
                return DeleteInstanceOutcome.NotFound;
            }

            // Eine laufende Instanz wird nie geloescht — auch nicht vom Betrieb. Wer sie
            // loswerden will, bricht sie zuerst ab; das ist ein eigener, sichtbarer Schritt
            // mit eigenem Ausgang, statt offene Aufgaben und Auftraege still verschwinden zu
            // lassen.
            if (!processInstance.IsFinished) return DeleteInstanceOutcome.StillRunning;

            await InstancePurge.ExecuteAsync(storageSystem, instanceId);
            storageSystem.CommitChanges();
            return DeleteInstanceOutcome.Deleted;
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>Der deployte Prozess eines Workflows samt der Version, aus der er stammt.</summary>
    /// <param name="Definition">Die deployte Version — die Kennung, unter der ihr Diagramm liegt.</param>
    /// <param name="Process">Der Prozess, der von Hand gestartet werden kann.</param>
    public sealed record DirectStartProcess(BpmnDefinition Definition, Process Process);

    /// <summary>
    /// Der Form-Key des Startformulars eines Workflows samt der Version, in der er steht.
    /// <see cref="FormKey"/> ist <c>null</c>, wenn der Workflow ohne Eingabe startet.
    /// </summary>
    public sealed record StartFormReference(Guid DefinitionId, string? FormKey);

    /// <summary>
    /// Das Startformular eines Workflows — oder <c>null</c> als Form-Key, wenn er keines hat.
    ///
    /// Bewusst derselbe Weg wie beim Start (Katalog, deployte Version, Prozessauflösung): Was
    /// die Konsole hier zu sehen bekommt, muss zu dem passen, was der Start gleich erwartet.
    /// </summary>
    public async Task<StartFormReference> GetStartFormReference(string relatedDefinitionId, string? processId = null,
        Guid? expectedDefinitionId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relatedDefinitionId);

        using var storageSystem = storageProvider.GetTransactionalStorage();
        var directStart = await ResolveDirectStart(storageSystem, relatedDefinitionId, processId, expectedDefinitionId);

        return new StartFormReference(directStart.Definition.Id, RequireStartFormKey(directStart.Process));
    }

    /// <summary>
    /// Startet die gebundene deployte Fassung mit persönlich inhaltsgebundenem
    /// Replay. Optionale externe Herkunft ist ausschließlich interne Metainformation;
    /// sie erweitert keine Benutzerrechte und wird nicht zur Formularvariable.
    /// </summary>
    public async Task<ProcessInstanceInfo> StartProcessInstance(
        string relatedDefinitionId,
        Variables? variables = null,
        string? processId = null,
        AuthenticatedSubject? initiator = null,
        IdempotencyRequest? idempotency = null,
        Guid? expectedDefinitionId = null,
        string? externalReference = null,
        string? startClientId = null)
    {
        // Auch interne Aufrufer haben denselben begrenzten Metadatenvertrag.
        // Vor Sperre/Idempotenzreservierung prüfen und niemals den Wert ausgeben.
        RequireExternalReference(externalReference);
        await _engineMutationLock.WaitAsync();
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(relatedDefinitionId);

            using var storageSystem = storageProvider.GetTransactionalStorage();
            var acquisition = await IdempotencyExecution.Acquire(storageSystem, idempotency);
            // Ein bereits erfolgreicher identischer Replay bleibt in seiner alten
            // Fassung gültig; die neue Versionsprüfung gilt erst für einen neuen Start.
            if (acquisition.IsReplay)
            {
                var replayId = acquisition.Record?.ProcessInstanceId
                    ?? throw new IdempotencyConflictException("The stored start result is incomplete.");
                return await storageSystem.InstanceStorage.GetProcessInstance(replayId);
            }
            var persistedMutationMayExist = false;
            try
            {
                var (deployedDefinition, process) =
                    await ResolveDirectStart(storageSystem, relatedDefinitionId, processId, expectedDefinitionId);

                // Vor jeder Zustandsänderung anhand des gebundenen Vertrags prüfen. Ein
                // direkter API-Aufruf besitzt keine geringeren Regeln als das Browserformular.
                if (RequireStartFormKey(process) is not null && variables is null)
                {
                    throw new InvalidOperationException(
                        $"The workflow \"{relatedDefinitionId}\" requires its start form. Send the form data as \"variables\".");
                }

                if (RequireStartFormKey(process) is { } startFormKey)
                    variables = await ValidateFormInputAsync(storageSystem, startFormKey, deployedDefinition.Id, variables);

                var processEngine = new ProcessEngine(process);
                var instance = processEngine.StartProcess(variables);
                // Metadaten gehören nicht in den Prozessvariablenscope. Der Master bleibt
                // bei allen folgenden Mutationen und Storage-Roundtrips erhalten.
                instance.MasterToken.Initiator = initiator;
                instance.MasterToken.StartClientId = startClientId;
                instance.MasterToken.ExternalReference = externalReference;
                var processInstanceInfo = CreateProcessInstanceInfo(
                    deployedDefinition.Id,
                    relatedDefinitionId,
                    process.Id,
                    instance,
                    []);

                // Ab hier kann ein nichttransaktionaler Adapter bereits einzelne Dateien
                // dauerhaft geschrieben haben. Bei einem späteren Fehler muss die offene
                // Reservierung erhalten bleiben, damit ein Retry nichts dupliziert.
                persistedMutationMayExist = true;
                await SaveInstance(
                    storageSystem,
                    instance,
                    relatedDefinitionId,
                    deployedDefinition.Id,
                    process.Id);
                if (acquisition.Record is not null)
                    await storageSystem.IdempotencyStorage.Complete(acquisition.Record.ScopeHash, processInstanceInfo.InstanceId);

                storageSystem.CommitChanges();
                return processInstanceInfo;
            }
            catch
            {
                try { await IdempotencyExecution.Abandon(storageSystem, acquisition, persistedMutationMayExist); }
                catch (Exception cleanupError)
                {
                    (logger ?? NullLogger<BpmnBusinessLogic>.Instance).LogWarning(cleanupError,
                        "Could not remove failed idempotency reservation {ScopeHash}.", acquisition.Record?.ScopeHash);
                }
                throw;
            }
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>Eine Herkunft ist nur begrenzte Metainformation, nie frei ausführbarer Inhalt oder Zugangsrecht.</summary>
    private static void RequireExternalReference(string? reference)
    {
        if (reference is null) return;
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 128)
            throw new ArgumentException("Invalid external reference.");
        for (var i = 0; i < reference.Length; i++)
        {
            var value = reference[i];
            if (char.IsControl(value) || char.IsLowSurrogate(value)
                || char.IsHighSurrogate(value) && (++i >= reference.Length || !char.IsLowSurrogate(reference[i])))
                throw new ArgumentException("Invalid external reference.");
        }
    }

    /// <summary>
    /// Sucht den von Hand startbaren Prozess eines Workflows: Katalogeintrag, deployte Version,
    /// Modell, Prozess. Start und Startformular-Abruf teilen sich den Weg, damit beide dieselbe
    /// Version und denselben Prozess sehen.
    /// </summary>
    private static async Task<DirectStartProcess> ResolveDirectStart(
        ITransactionalStorage storageSystem,
        string relatedDefinitionId,
        string? processId,
        Guid? expectedDefinitionId)
    {
        // Der Katalogeintrag entscheidet, ob es den Workflow gibt. Ohne diese Pruefung liesse
        // sich eine Version starten, die nach dem Loeschen des Workflows noch liegt — etwa
        // weil ein paralleles Speichern sie erst danach geschrieben hat.
        var metaDefinitions = await storageSystem.DefinitionStorage.GetAllMetaDefinitions();
        if (metaDefinitions.All(metaDefinition => metaDefinition.DefinitionId != relatedDefinitionId))
        {
            throw new DefinitionStorageNotFoundException(
                $"No workflow \"{relatedDefinitionId}\" exists in the catalog.");
        }

        var deployedDefinition = await storageSystem.DefinitionStorage.GetDeployedDefinition(relatedDefinitionId)
            ?? throw new InvalidOperationException(
                $"No deployed definition is available for workflow \"{relatedDefinitionId}\".");
        // Ein gültiger Versionswechsel zu reinem Message-/Timerstart soll ebenfalls
        // den expliziten Formular-Versionskonflikt liefern, nicht erst einen Parser-
        // oder Startbarkeitsfehler der anderen Fassung.
        RequireDisplayedDefinition(deployedDefinition.Id, expectedDefinitionId);

        var xmlData = await storageSystem.DefinitionStorage.GetBinary(deployedDefinition.Id);
        var model = ModelParser.ParseModel(xmlData);

        return new DirectStartProcess(
            deployedDefinition,
            ResolveDirectStartProcess(model, deployedDefinition, processId));
    }

    private static void RequireDisplayedDefinition(Guid deployedId, Guid? expectedId)
    {
        if (expectedId.HasValue && expectedId.Value != deployedId)
            throw new WorkflowVersionConflictException();
    }

    /// <summary>
    /// Der Form-Key des Startformulars, oder <c>null</c>, wenn der Prozess keines hat. Ist er
    /// nicht eindeutig, ist das ein fachlicher Fehler und kein stiller Zufallstreffer.
    /// </summary>
    private static string? RequireStartFormKey(Process process)
    {
        var startForm = FlowzerStartForm.FormKeyOf(process);
        if (startForm.ErrorMessage is not null)
        {
            throw new InvalidOperationException(startForm.ErrorMessage);
        }

        return startForm.FormKey;
    }

    /// <param name="migrations">
    /// Die Migrationsspur, die geschrieben werden soll. <c>null</c> heisst „die gespeicherte
    /// uebernehmen" — der Normalfall jeder gewoehnlichen Mutation.
    /// </param>
    /// <param name="movedTaskTokenIds">
    /// Tokens, deren Knoten sich durch eine Zuordnung von Hand aendert. Nur der Instanzumzug
    /// kennt diesen Fall; fuer jeden anderen Schreibvorgang bleibt ein Knotenwechsel unter
    /// derselben Tokenkennung ein mehrdeutiger Altbestand.
    /// </param>
    /// <param name="modifications">
    /// Die Eingriffsspur, die geschrieben werden soll. <c>null</c> heisst wie bei
    /// <paramref name="migrations"/> „die gespeicherte uebernehmen".
    /// </param>
    private async Task SaveInstance(ITransactionalStorage storageSystem, InstanceEngine instance,
        string relatedDefinitionId, Guid definitionId, string processId,
        IReadOnlyList<InstanceMigrationRecord>? migrations = null,
        IReadOnlySet<Guid>? movedTaskTokenIds = null,
        IReadOnlyList<InstanceModificationRecord>? modifications = null)
    {
        await PersistInstance(storageSystem, instance, relatedDefinitionId, definitionId, processId,
            migrations, movedTaskTokenIds, modifications);

        // Erst speichern, dann senden und aufrufen: Die Anmeldungen dieser Instanz stehen damit
        // schon in der Ablage, wenn eine ausgehende Nachricht auf einen wartenden Zweig
        // derselben Instanz korreliert. Alles bleibt in der Transaktion des Aufrufers.
        await RunProcessExchange(storageSystem,
            new InstanceContext(instance, relatedDefinitionId, definitionId, processId));

        // Ein gestarteter Aufruf haengt seine Kindinstanz an das wartende Token, und ein sofort
        // fertiger Kindvorgang laesst diese Instanz gleich weiterlaufen. Beides entsteht erst im
        // Austausch und muss deshalb noch einmal geschrieben werden.
        await PersistInstance(storageSystem, instance, relatedDefinitionId, definitionId, processId,
            migrations, movedTaskTokenIds, modifications);
    }

    /// <summary>
    /// Schreibt Anmeldungen, Instanzdatensatz und Laufzeitverlauf — ohne Zustellung ausgehender
    /// Nachrichten. Der Zustellpfad selbst benutzt diese Überladung, damit das Speichern eines
    /// Empfängers nicht erneut in die Zustellung zurückspringt.
    /// </summary>
    private async Task PersistInstance(ITransactionalStorage storageSystem, InstanceEngine instance,
        string relatedDefinitionId, Guid definitionId, string processId,
        IReadOnlyList<InstanceMigrationRecord>? migrations = null,
        IReadOnlySet<Guid>? movedTaskTokenIds = null,
        IReadOnlyList<InstanceModificationRecord>? modifications = null)
    {
        await SaveSubscriptions(storageSystem, instance, relatedDefinitionId, definitionId, processId,
            instance.InstanceId, movedTaskTokenIds);
        await AddOrUpdateInstance(
            definitionId, relatedDefinitionId, processId, storageSystem, instance, migrations, modifications);
        await SaveRuntimeNodeEvents(storageSystem, instance, definitionId);
    }

    private InstanceEngine StartProcessByMessage(Guid definitionsId, string relatedDefinitionId,
        Process process, Message message)
    {
        var processEngine = new ProcessEngine(process);
        var instance = processEngine.HandleMessage(message);
        return instance;
    }

    private async Task AddOrUpdateInstance(Guid definitionId, string relatedDefinitionId, string processId,
        ITransactionalStorage storageSystem, InstanceEngine instance,
        IReadOnlyList<InstanceMigrationRecord>? migrations,
        IReadOnlyList<InstanceModificationRecord>? modifications = null)
    {
        // Der Datensatz einer Instanz wird bei jedem Speichern frisch aus dem Engine-Zustand
        // gebaut; die Eingriffsspuren stehen aber ausschliesslich in der Ablage. Ohne dieses
        // Nachlesen loeschte der naechste gewoehnliche Schreibvorgang — etwa der Abschluss
        // einer Aufgabe — die Geschichte der Versionswechsel und Anpassungen still weg.
        var stored = migrations is null || modifications is null
            ? await ReadTrace(storageSystem, instance.InstanceId)
            : null;

        await storageSystem.InstanceStorage.AddOrUpdateInstance(CreateProcessInstanceInfo(
            definitionId,
            relatedDefinitionId,
            processId,
            instance,
            migrations ?? stored?.Migrations ?? [],
            modifications ?? stored?.Modifications ?? []));
    }

    /// <summary>Die gespeicherten Spuren einer Instanz, oder <c>null</c>, wenn es sie noch nicht gibt.</summary>
    private static async Task<ProcessInstanceInfo?> ReadTrace(
        ITransactionalStorage storageSystem, Guid instanceId)
    {
        try
        {
            return await storageSystem.InstanceStorage.GetProcessInstance(instanceId);
        }
        // Eine neu gestartete Instanz liegt noch nicht in der Ablage; sie hat keine Spur.
        catch (Exception exception) when (exception is FileNotFoundException or KeyNotFoundException)
        {
            return null;
        }
    }

    private async Task RestoreInstanceTimerSubscriptions()
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            Guid[] activeInstanceIds;
            using (var storageSystem = storageProvider.GetTransactionalStorage())
            {
                activeInstanceIds = (await storageSystem.InstanceStorage.GetAllActiveInstances())
                    .Select(instance => instance.InstanceId)
                    .ToArray();
            }

            // Je Instanz eine eigene Transaktion: So haelt der Hochlauf nie die Sperren aller
            // Instanzen zugleich und blockiert die Arbeit eines zweiten API-Prozesses nicht.
            foreach (var instanceId in activeInstanceIds)
            {
                await RestoreInstanceTimerSubscriptions(instanceId);
            }
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    private async Task RestoreInstanceTimerSubscriptions(Guid instanceId)
    {
        using var storageSystem = storageProvider.GetTransactionalStorage();
        await storageSystem.InstanceStorage.LockForMutation(instanceId);

        // Erst unter der Instanzsperre lesen: Ein anderer API-Prozess kann die Instanz seit der
        // Uebersicht weitergefuehrt, beendet oder geloescht haben. Ihr alter Stand schriebe
        // bereits erledigte Timer zurueck.
        var processInstance = await ReadTrace(storageSystem, instanceId);
        if (processInstance is null || processInstance.IsFinished) return;

        if (!HasSingleMasterToken(processInstance))
        {
            (logger ?? NullLogger<BpmnBusinessLogic>.Instance).LogWarning(
                "Skipping timer subscription restore for instance {InstanceId} because the stored token set has no single master token.",
                processInstance.InstanceId);
            return;
        }

        var instance = new InstanceEngine(processInstance.Tokens);
        instance.InstanceId = processInstance.InstanceId;
        await SaveActiveTimers(
            storageSystem,
            instance,
            processInstance.metaDefinitionId,
            processInstance.DefinitionId,
            processInstance.ProcessId,
            processInstance.InstanceId);
        storageSystem.CommitChanges();
    }

    private async Task<int> HandleStartTimer(
        ITransactionalStorage storageSystem,
        TimerSubscription timerSubscription,
        DateTime time)
    {
        var xmlData = await storageSystem.DefinitionStorage.GetBinary(timerSubscription.DefinitionId);
        var model = ModelParser.ParseModel(xmlData);
        var process = model.GetProcesses().FirstOrDefault(candidate => candidate.Id == timerSubscription.ProcessId);
        if (process == null)
        {
            throw new FileNotFoundException(
                $"No process with the id \"{timerSubscription.ProcessId}\" was found in the definition with the id \"{timerSubscription.DefinitionId}\".");
        }

        var startEvent = process.FlowElements
            .OfType<FlowzerTimerStartEvent>()
            .SingleOrDefault(candidate => string.Equals(candidate.Id, timerSubscription.FlowNodeId, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"No timer start event with the id \"{timerSubscription.FlowNodeId}\" was found in the process \"{timerSubscription.ProcessId}\".");

        var processedTimers = 0;
        TimerSubscription? currentTimerSubscription = timerSubscription;

        while (currentTimerSubscription != null && currentTimerSubscription.DueAt <= time)
        {
            var processEngine = new ProcessEngine(process);
            var instance = processEngine.StartProcessByTimerStartEvent(currentTimerSubscription.FlowNodeId);
            await SaveInstance(
                storageSystem,
                instance,
                currentTimerSubscription.RelatedDefinitionId,
                currentTimerSubscription.DefinitionId,
                currentTimerSubscription.ProcessId);
            processedTimers++;

            if (!TryAdvanceStartTimerSubscription(startEvent, currentTimerSubscription, out currentTimerSubscription))
            {
                currentTimerSubscription = null;
                break;
            }
        }

        await storageSystem.SubscriptionStorage.RemoveTimerSubscription(timerSubscription.Id);

        if (currentTimerSubscription != null)
        {
            await storageSystem.SubscriptionStorage.AddTimerSubscription(currentTimerSubscription);
        }

        return processedTimers;
    }

    private async Task HandleInstanceTimers(ITransactionalStorage storageSystem, Guid instanceId, DateTime time)
    {
        await storageSystem.InstanceStorage.LockForMutation(instanceId);
        var processInstance = await storageSystem.InstanceStorage.GetProcessInstance(instanceId);
        var instance = new InstanceEngine(processInstance.Tokens);
        instance.InstanceId = processInstance.InstanceId;
        instance.HandleTime(time);
        await SaveInstance(storageSystem, instance, processInstance.metaDefinitionId, processInstance.DefinitionId, processInstance.ProcessId);
    }

    private static bool HasSingleMasterToken(ProcessInstanceInfo processInstance)
    {
        return processInstance.Tokens.Count(token => token.ParentTokenId == null) == 1;
    }

    private static bool TryAdvanceStartTimerSubscription(
        FlowzerTimerStartEvent startEvent,
        TimerSubscription timerSubscription,
        out TimerSubscription? nextTimerSubscription)
    {
        var initialSchedule = TimerScheduleCalculator.CreateInitialSchedule(
            timerSubscription.DueAt,
            startEvent.TimerDefinition,
            startEvent);

        var currentSchedule = new TimerSchedule(
            timerSubscription.DueAt,
            initialSchedule.RepeatInterval,
            timerSubscription.RemainingOccurrences ?? initialSchedule.RemainingOccurrences);

        if (!TimerScheduleCalculator.TryAdvanceSchedule(currentSchedule, out var nextSchedule))
        {
            nextTimerSubscription = null;
            return false;
        }

        nextTimerSubscription = new TimerSubscription
        {
            Id = timerSubscription.Id,
            DueAt = nextSchedule.DueAt,
            FlowNodeId = timerSubscription.FlowNodeId,
            Kind = timerSubscription.Kind,
            ProcessId = timerSubscription.ProcessId,
            RelatedDefinitionId = timerSubscription.RelatedDefinitionId,
            DefinitionId = timerSubscription.DefinitionId,
            ProcessInstanceId = timerSubscription.ProcessInstanceId,
            TokenId = timerSubscription.TokenId,
            RemainingOccurrences = nextSchedule.RemainingOccurrences
        };
        return true;
    }

    private static Process ResolveDirectStartProcess(
        Definitions model,
        BpmnDefinition deployedDefinition,
        string? processId)
    {
        var executableProcesses = model
            .GetProcesses()
            .Where(process => process.IsExecutable)
            .ToArray();

        if (executableProcesses.Length == 0)
        {
            throw new InvalidOperationException(
                $"The deployed definition \"{deployedDefinition.DefinitionId}\" does not contain an executable process.");
        }

        var process = string.IsNullOrWhiteSpace(processId)
            ? executableProcesses.Length switch
            {
                1 => executableProcesses[0],
                _ => throw new InvalidOperationException(
                    $"The deployed definition \"{deployedDefinition.DefinitionId}\" contains multiple executable processes. Manual UI starts currently require exactly one executable process.")
            }
            : executableProcesses.SingleOrDefault(candidate =>
                  string.Equals(candidate.Id, processId, StringComparison.Ordinal))
              ?? throw new InvalidOperationException(
                  $"The executable process \"{processId}\" was not found in deployed definition \"{deployedDefinition.DefinitionId}\".");

        var directStartFlowNodes = process.GetStartFlowNodes()
            .Where(flowNode =>
                flowNode.GetType() == typeof(StartEvent) ||
                flowNode.GetType() == typeof(BPMN.Activities.Activity))
            .ToArray();

        return directStartFlowNodes.Length switch
        {
            0 => throw new InvalidOperationException(
                $"The process \"{process.Id}\" cannot be started directly from the UI because it has no plain start event."),
            1 => process,
            _ => throw new InvalidOperationException(
                $"The process \"{process.Id}\" contains multiple plain start entries. Manual UI starts currently require exactly one plain start path.")
        };
    }

    private static ProcessInstanceInfo CreateProcessInstanceInfo(
        Guid definitionId,
        string relatedDefinitionId,
        string processId,
        InstanceEngine instance,
        IReadOnlyList<InstanceMigrationRecord> migrations,
        IReadOnlyList<InstanceModificationRecord>? modifications = null)
    {
        return new ProcessInstanceInfo
        {
            Migrations = [.. migrations],
            Modifications = [.. modifications ?? []],
            InstanceId = instance.InstanceId,
            // Die Herkunft steht am Master-Token und ueberlebt damit jeden Storage-Roundtrip.
            // Sie hier abzuleiten haelt Datensatz und Tokenstand ohne zweite Quelle zusammen.
            ParentInstanceId = instance.MasterToken.CallingInstanceId,
            ParentTokenId = instance.MasterToken.CallingTokenId,
            metaDefinitionId = relatedDefinitionId,
            DefinitionId = definitionId,
            ProcessId = processId,
            Tokens = instance.Tokens,
            IsFinished = instance.IsFinished,
            State = instance.State,
            FailureReason = instance.FailureReason,
            MessageSubscriptionCount = instance.ActiveCatchMessages.Count,
            SignalSubscriptionCount = instance.ActiveCatchSignals.Count,
            UserTaskSubscriptionCount = instance.GetActiveUserTasks().Count(),
            ServiceSubscriptionCount = instance.GetActiveServiceTasks().Count()
        };
    }




    /// <summary>Ergebnis eines Loeschversuchs an einem Formular.</summary>
    /// <param name="Metadata">Das geloeschte Formular; <c>null</c>, wenn es keines gab.</param>
    /// <param name="UsedBy">Workflows, die es benutzen. Nicht leer heisst: nichts geloescht.</param>
    public sealed record FormDeletion(FormMetadata? Metadata, IReadOnlyList<string> UsedBy);

    /// <summary>
    /// Loescht ein Formular samt allen Versionen — aber nur, wenn kein Workflow es braucht.
    ///
    /// Laeuft unter derselben Sperre wie das Deployen, und zwar vollstaendig: Auch der Name
    /// wird hier drin gelesen. Ausserhalb gelesen liesse sich zwischendurch umbenennen und
    /// ein Workflow auf den neuen Namen deployen — die Pruefung suchte dann nach dem alten.
    /// </summary>
    public async Task<FormDeletion> DeleteFormIfUnused(Guid formId)
    {
        await _engineMutationLock.WaitAsync();
        try
        {
            using var storageSystem = storageProvider.GetTransactionalStorage();

            var metadata = (await storageSystem.FormStorage.GetFormMetadatas())
                .FirstOrDefault(candidate => candidate.FormId == formId);
            if (metadata is null)
            {
                return new FormDeletion(null, []);
            }

            var benutztVon = await FindWorkflowsUsingForm(storageSystem, formId, metadata.Name);
            if (benutztVon.Count > 0)
            {
                return new FormDeletion(metadata, benutztVon);
            }

            await storageSystem.FormStorage.DeleteFormMetaData(formId);
            storageSystem.CommitChanges();
            return new FormDeletion(metadata, []);
        }
        finally
        {
            _engineMutationLock.Release();
        }
    }

    /// <summary>
    /// Nennt die Workflows, deren Aufgaben dieses Formular benutzen.
    ///
    /// Geprueft wird zweierlei: die jeweils <em>deployte</em> Fassung jedes Katalogeintrags —
    /// daraus entstehen kuenftige Instanzen — und die Fassungen, auf denen noch Instanzen
    /// <em>laufen</em>. Letztere sind der Fall, den man leicht uebersieht: Wird eine Version
    /// abgeloest, die das Formular benutzt, warten ihre Instanzen weiter auf die Aufgabe.
    /// Ohne das Formular liefe die in „No form named …".
    ///
    /// Verwiesen wird im BPMN ueber den Namen des Formulars (<c>formKey</c>, wahlweise mit
    /// angehaengter Version) oder ueber seine Kennung (<c>formId</c>). Beides zaehlt.
    /// </summary>
    private static async Task<List<string>> FindWorkflowsUsingForm(
        ITransactionalStorage storageSystem,
        Guid formId,
        string formName)
    {
        // Fassung -> Anzeigename. Mehrere Instanzen teilen sich eine Fassung; jede nur einmal
        // lesen und parsen.
        var zuPruefen = new Dictionary<Guid, string>();

        foreach (var metaDefinition in await storageSystem.DefinitionStorage.GetAllMetaDefinitions())
        {
            var deployed = await storageSystem.DefinitionStorage.GetDeployedDefinition(metaDefinition.DefinitionId);
            if (deployed is not null)
            {
                zuPruefen[deployed.Id] = metaDefinition.Name ?? metaDefinition.DefinitionId;
            }
        }

        foreach (var instanz in await storageSystem.InstanceStorage.GetAllActiveInstances())
        {
            zuPruefen.TryAdd(instanz.DefinitionId, instanz.metaDefinitionId);
        }

        var treffer = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (definitionId, anzeigename) in zuPruefen)
        {
            Definitions modell;
            try
            {
                modell = ModelParser.ParseModel(await storageSystem.DefinitionStorage.GetBinary(definitionId));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // Fail-closed: Ein Modell, das sich nicht lesen laesst, koennte das Formular
                // benutzen. Es zu ueberspringen hiesse, im Zweifel zu loeschen.
                treffer.Add(anzeigename);
                continue;
            }

            if (BenutztFormular(modell, formId, formName))
            {
                treffer.Add(anzeigename);
            }
        }

        return [.. treffer];
    }

    /// <summary>
    /// Sucht in allen Prozessen einer Definition, auch in Subprozessen. Neben den menschlichen
    /// Aufgaben zaehlt das Startformular am Startereignis mit: Waere es geloescht, liesse sich
    /// der Workflow nicht mehr starten, obwohl keine Aufgabe auf das Formular zeigt.
    ///
    /// Startereignisse zaehlen nur unmittelbar im Prozess — dieselbe Grenze wie in
    /// <see cref="FlowzerStartForm"/>. Ein Startereignis im Subprozess startet den Subprozess
    /// und nie den Workflow; sein Form-Key bliebe wirkungslos und sperrte das Formular
    /// dauerhaft gegen das Loeschen.
    /// </summary>
    private static bool BenutztFormular(Definitions modell, Guid formId, string formName)
    {
        var prozesse = modell.GetProcesses().ToArray();

        return prozesse
                   .SelectMany(AlleFlowElemente)
                   .OfType<UserTask>()
                   .Any(aufgabe => VerweistAufFormular(aufgabe.Implementation, formId, formName))
               || prozesse
                   .SelectMany(prozess => prozess.FlowElements)
                   .OfType<StartEvent>()
                   .Any(start => VerweistAufFormular(start.FlowzerFormKey, formId, formName));
    }

    /// <summary>
    /// Alle Flow-Elemente eines Behaelters, auch die in Subprozessen. Ohne den Abstieg blieben
    /// Aufgaben in einem Subprozess unsichtbar — und ihr Formular loeschbar.
    /// </summary>
    private static IEnumerable<FlowElement> AlleFlowElemente(IFlowElementContainer behaelter)
    {
        foreach (var element in behaelter.FlowElements)
        {
            yield return element;

            if (element is IFlowElementContainer verschachtelt)
            {
                foreach (var tieferliegend in AlleFlowElemente(verschachtelt))
                {
                    yield return tieferliegend;
                }
            }
        }
    }

    /// <summary>
    /// Vergleicht einen Form-Key mit Name und Kennung eines Formulars. Der Name wird mit
    /// derselben Regel herausgeloest wie beim Aufloesen zur Laufzeit — sonst koennte ein Name
    /// mit Doppelpunkt hier anders zerlegt werden als dort.
    /// </summary>
    private static bool VerweistAufFormular(string? formKey, Guid formId, string formName)
    {
        if (string.IsNullOrWhiteSpace(formKey))
        {
            return false;
        }

        var schluessel = formKey.Trim();

        // Der Parser nimmt auch eine Kennung statt eines Namens an.
        if (Guid.TryParse(schluessel, out var verwieseneKennung) && verwieseneKennung == formId)
        {
            return true;
        }

        return string.Equals(
            FormKeyResolver.ExtractFormName(schluessel),
            formName,
            StringComparison.OrdinalIgnoreCase);
    }

}

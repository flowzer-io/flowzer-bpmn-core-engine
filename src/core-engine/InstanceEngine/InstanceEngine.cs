using core_engine.Exceptions;
using core_engine.Extensions;

namespace core_engine;

public partial class InstanceEngine
{
    public void Start(Variables? data)
    {
        CreateInitialTokens(data);
        if (Tokens.Count == 0) throw new FlowzerRuntimeException("No tokens created");
        Run();
    }

    private void Run()
    {
        var loopDetection = 200;
        while (Tokens.Any(token => token.State is FlowNodeState.Ready or FlowNodeState.Completing))
        {
            if (loopDetection-- == 0)
            {
                throw new EndlessLoopException();
            }
            RunSingleStep();
        }
    }

    private void RunSingleStep()
    {
        //generate new tokens for multi instance parallel activities
        foreach (var token in Tokens.Where(token => token.State is FlowNodeState.Ready).ToArray())
        {
            PrepareInputData(token);
            token.State = FlowNodeState.Active;

        }

        var activeTokens = Tokens.Where(token => token.State is FlowNodeState.Active).ToArray();
        
        //Execute all active Tokens, without MultiInstance
        foreach (var token in activeTokens.Where(t => 
                     t.CurrentBaseElement is 
                         not Activity { LoopCharacteristics: MultiInstanceLoopCharacteristics } and 
                         not BPMN.Process.Process and 
                         not SubProcess))
        {
            // Ein zuvor in diesem Schritt gefangener BPMN-Fehler kann diesen Token bereits
            // zurueckgezogen haben. Ohne diese Pruefung wuerde ihn sein Handler wiederbeleben.
            if (token.State != FlowNodeState.Active) continue;

            if (!FlowNodeHandlers.TryGetValue(token.CurrentBaseElement.GetType(), out var handler))
                throw new InvalidOperationException($"No handler found for {token.CurrentBaseElement.GetType()}");

            try
            {
                handler.Execute(this, token);
            }
            catch (Exception)
            {
                token.State = FlowNodeState.Failing;
                //TODO: Handle Exception
                throw;
            }
        }
     
        //Complete all Completing Tokens
        foreach (var token in Tokens.Where(token => token.State is FlowNodeState.Completing).ToArray())
        {
            WithdrawEventGroupSiblings(token);
            token.State = FlowNodeState.Completed;
            PrepareOutputData(token);
            
            var parentToken = Tokens.SingleOrDefault(t => t.Id == token.ParentTokenId);
            if (parentToken?.CurrentFlowNode is Activity { LoopCharacteristics: MultiInstanceLoopCharacteristics })
            {
                // new MultiInstanceHandler().CompleteMultiInstance(this, parentToken);
                continue; // Don´t create Outgoing Tokens for MultiInstance Children Tokens
            } 

            if (!FlowNodeHandlers.TryGetValue(token.CurrentBaseElement.GetType(), out var handler))
                handler = new DefaultFlowNodeHandler(); // "There is no handler for this flow node";

            var newTokens = handler.GenerateOutgoingTokens(FlowzerConfig, this, token);
            if (newTokens != null)
                Tokens.AddRange(newTokens);
        }

        // Execute all MultiInstance Tokens
        foreach (var token in activeTokens.Where(t => t.CurrentBaseElement is Activity {
                     LoopCharacteristics: MultiInstanceLoopCharacteristics } ))
        {
            if (token.State != FlowNodeState.Active) continue;
            new MultiInstanceHandler().Execute(this, token);
        }
        
        // Process- und SubProcess-Tokens werden rückwärts durchlaufen, damit abgeschlossene Kindtokens
        // zuerst ausgewertet werden und die Ausführungsreihenfolge unter aktuellen .NET-Laufzeiten deterministisch bleibt.
        foreach (var token in activeTokens.AsEnumerable().Reverse().Where(t => t.CurrentBaseElement is BPMN.Process.Process or SubProcess))
        {
            if (token.State != FlowNodeState.Active) continue;
            new ProcessFlowNodeHandler().Execute(this, token);
            new DefaultFlowNodeHandler().GenerateOutgoingTokens(FlowzerConfig, this, token);
        }
        
        foreach (var token in Tokens.Where(token => token.State is FlowNodeState.Terminating))
        {
            // ToDo: Hier kann man noch Nachrichtenflüsse einbauen etc.
            token.State = FlowNodeState.Terminated;
        }
    }

    /// <summary>
    /// Ein ereignisbasiertes Gateway stellt mehrere Ereignisse gleichzeitig scharf; genau eines
    /// gewinnt. Sobald ein Mitglied der Gruppe abschliesst, werden die uebrigen zurueckgezogen —
    /// damit verschwinden auch ihre Message-, Signal- und Timer-Subscriptions.
    /// </summary>
    private void WithdrawEventGroupSiblings(Token token)
    {
        if (token.EventGroupId is not { } eventGroupId) return;

        foreach (var sibling in Tokens.Where(candidate =>
                     candidate.EventGroupId == eventGroupId
                     && candidate.Id != token.Id
                     && candidate.State is FlowNodeState.Ready or FlowNodeState.Active))
        {
            sibling.State = FlowNodeState.Withdrawn;
        }
    }

    private void CreateInitialTokens(Variables? data)
    {
        foreach (var processStartFlowNode in Process.GetStartFlowNodes().Where(flowNode =>
                     flowNode.GetType() == typeof(StartEvent) || flowNode.GetType() == typeof(Activity)))
        {
            var token = CreateNewToken(data, processStartFlowNode, null);
            Tokens.Add(token);
        }
    }

    private Token CreateNewToken(Variables? data, FlowElement currentFlowNode, Token? previousToken)
    {
        var token = new Token
        {
            ParentTokenId = MasterToken.Id,
            CurrentBaseElement = 
                currentFlowNode.ApplyResolveExpression<FlowNode>(FlowzerConfig.ExpressionHandler.ResolveString,
                    MasterToken.OutputData!),
            ActiveBoundaryEvents = ((Process)MasterToken.CurrentBaseElement)
                .FlowElements
                .OfType<BoundaryEvent>()
                .Where(b => b.AttachedToRef == currentFlowNode)
                .Select(b => b.ApplyResolveExpression<BoundaryEvent>(FlowzerConfig.ExpressionHandler.ResolveString,
                    MasterToken.OutputData!)).ToList(),
            OutputData = data,
            PreviousToken = previousToken,
            ProcessInstanceId = MasterToken.ProcessInstanceId
        };
        return token;
    }

    /// <summary>
    /// Überträgt die Variablen des Prozesses in die Input-Daten des Tokens. Dabei wird auf die InputSet des
    /// FlowNodes geachtet. Gibt es keine, so werden alle Prozessvariablen übertragen.
    /// </summary>
    /// <param name="token">Der Token, in welchen der aktuelle Input Datensatz persistiert wird.</param>
    private void PrepareInputData(Token token)
    {
        if (token.CurrentFlowNode is not IFlowzerInputMapping mapping || mapping.InputMappings == null || mapping.InputMappings.Count == 0)
        {
            return;
        }

        // Eingänge gehören zum einzelnen Durchlauf: Erst dort gibt es das aktuelle Element.
        if (IsMultiInstanceBody(token)) return;

        // Ein Durchlauf bringt sein Element und den Schleifenzähler als eigene Variablen mit.
        // Sie müssen für die Zuordnung sichtbar bleiben und verdecken gleichnamige des Scopes.
        var body = Tokens.SingleOrDefault(t => t.Id == token.ParentTokenId && IsMultiInstanceBody(t));
        var loopVariables = body == null ? null : token.Variables;

        token.Variables = new Variables();

        mapping.InputMappings?.ForEach(ioMapping =>
        {
            // Ein expliziter Subprozess-Eingang liest vor seiner Scope-Erzeugung
            // aus dem Parent, niemals aus dem eben initialisierten leeren eigenen Scope.
            // Der Körper einer Mehrfachausführung hat keine eigenen Variablen; ein Durchlauf
            // liest deshalb aus dem Scope, in dem die Mehrfachausführung steht.
            var variablesToken = GetMappedSubProcessScope(body ?? token)
                ?? GetCorrectVariablesToken(body ?? token, ioMapping.Source,
                    includeCurrentToken: body == null && token.CurrentFlowNode is not SubProcess);
            if (variablesToken.Variables == null)
                throw new FlowzerRuntimeException($"Variable {ioMapping.Source} not found in any parent token");
            
            var sourceVariables = loopVariables == null
                ? variablesToken.Variables
                : Overlay(variablesToken.Variables, loopVariables);

            token.Variables.TryAdd(ioMapping.Target,
                FlowzerConfig.ExpressionHandler.GetValue(sourceVariables, ioMapping.Source));
        });
    }

    private static Variables Overlay(Variables scope, Variables local)
    {
        var merged = new Variables();
        var values = (IDictionary<string, object?>)merged;
        foreach (var (key, value) in (IDictionary<string, object?>)scope) values[key] = value;
        foreach (var (key, value) in (IDictionary<string, object?>)local) values[key] = value;
        return merged;
    }

    /// <summary>
    /// Alles, was die Abbruchbedingung nach einem Durchlauf sieht: die umgebenden Variablen, darüber
    /// Element und Zähler, darüber die eigenen Werte. Element und Zähler kommen eigens dazu, weil eine
    /// Eingangszuordnung sie aus den Variablen des Durchlaufs entfernt.
    /// </summary>
    internal Variables GetLoopVariables(Token run, Variables loopVariables)
    {
        var visible = Overlay(loopVariables, run.Variables ?? new Variables());
        for (var scope = Parent(run); scope is not null; scope = Parent(scope))
            if (scope.Variables is not null) visible = Overlay(scope.Variables, visible);
        return visible;

        Token? Parent(Token token) => Tokens.SingleOrDefault(t => t.Id == token.ParentTokenId);
    }

    public Token GetCorrectVariablesToken(Token token, string name, bool includeCurrentToken = true)
    {
        var variablesToken = token;
        if (!includeCurrentToken)
        {
            if (token.ParentTokenId == null)
                throw new FlowzerRuntimeException("Für die Variablensuche im Parent-Scope existiert kein ParentToken.");

            variablesToken = Tokens.SingleOrDefault(t => t.Id == token.ParentTokenId)
                             ?? throw new FlowzerRuntimeException(
                                 $"Das ParentToken {token.ParentTokenId} konnte für die Variablensuche nicht gefunden werden.");
        }
        
        var variablenName = name.Contains('.') ? name[..name.IndexOf('.')] : name;
        
        // Suche in der Kette bis zum MasterToken, ob es ein Token mit der definierten Variable gibt.
        do
        {
            if (variablesToken.Variables != null &&
                variablesToken.Variables.HasProperty(variablenName))
                return variablesToken;

            // Die höchste Ebene, die für das Schreiben/Lesen noch sinnvoll ist, ist die
            // aktuelle (Sub-)Process-Ebene. Existiert die Variable dort noch nicht, wird
            // sie in genau diesem Scope angelegt.
            if (variablesToken.CurrentBaseElement is BPMN.Process.Process or SubProcess)
                return variablesToken;

            variablesToken = Tokens.Single(t => t.Id == variablesToken.ParentTokenId);
        } while (variablesToken.Variables == null);

        return MasterToken;
    }

    /// <summary>
    /// Überträgt die Output-Variablen des Tokens in die Variablen des Parents. Dabei wird auf die OutputSet des
    /// FlowNodes geachtet. Gibt es keine, so werden alle Variablen übertragen.
    /// </summary>
    /// <param name="token">Der Token, in welchen der aktuelle Output Datensatz persistiert ist.</param>
    private void PrepareOutputData(Token token)
    {
        if (token.CurrentFlowNode is not IFlowzerOutputMapping mapping)
            return;

        var isMultiInstanceToken = token.CurrentFlowNode is Activity
        {
            LoopCharacteristics: MultiInstanceLoopCharacteristics
        };

        if (isMultiInstanceToken && token.OutputData != null)
        {
            foreach (var (key, value) in token.OutputData)
            {
                var variablesToken = GetCorrectVariablesToken(token, key, includeCurrentToken: false);
                variablesToken.Variables ??= new Variables();
                variablesToken.Variables.SetValue(key, value);
            }

            if (mapping.OutputMappings?.Count is not > 0)
                return;
        }

        if (mapping.OutputMappings?.Count > 0)
            mapping.OutputMappings?.ForEach(ioMapping =>
            {
                // Stimmen einer explizit gemappten Prüfrunde bleiben in dieser Runde.
                // Historische Tasks ohne solchen Scope behalten den bisherigen Schreibpfad.
                var variablesToken = GetMappedSubProcessScope(token)
                    ?? GetCorrectVariablesToken(token, ioMapping.Target,
                        includeCurrentToken: token.CurrentFlowNode is not SubProcess { InputMappings.Count: > 0 });
                variablesToken.Variables ??= new Variables();
                var value = FlowzerConfig.ExpressionHandler.GetValue(token.OutputData as dynamic, ioMapping.Source);
                ExpandoHelper.SetValue(variablesToken.Variables, ioMapping.Target, value);
            });
        else if (token.OutputData != null)
        {
            foreach (var (key, value) in token.OutputData!)
            {
                // Ungemappte Subprozesse tragen historisch den vollständigen Root als
                // OutputData. Dieser Alias darf keinen geschlossenen Parent-Scope erweitern.
                var variablesToken = (token.CurrentFlowNode is SubProcess and not { InputMappings.Count: > 0 }
                        ? null : GetMappedSubProcessScope(token))
                    ?? GetCorrectVariablesToken(token, key,
                        includeCurrentToken: token.CurrentFlowNode is not SubProcess { InputMappings.Count: > 0 });
                variablesToken.Variables ??= new Variables();
                variablesToken.Variables.SetValue(key, value);
            }
        }
    }

    private static readonly Dictionary<Type, IFlowNodeHandler> FlowNodeHandlers = new()
    {
        { typeof(StartEvent), new DefaultFlowNodeHandler() },
        { typeof(FlowzerMessageStartEvent), new DefaultFlowNodeHandler() },
        { typeof(EndEvent), new DefaultFlowNodeHandler() },
        { typeof(BPMN.Activities.Task), new DefaultFlowNodeHandler() },
        // Manuelle Arbeit findet außerhalb der Engine statt. Wie ein generischer
        // Task durchlaufen, aber niemals unbekannte Spezialtypen pauschal überspringen.
        { typeof(ManualTask), new DefaultFlowNodeHandler() },
        { typeof(ExclusiveGateway), new ExclusiveGatewayHandler() },
        { typeof(ParallelGateway), new ParallelGatewayHandler() },
        { typeof(ServiceTask), new DoNothingFlowNodeHandler() },
        { typeof(InclusiveGateway), new InclusiveGatewayHandler() },
        // Stellt alle Folgeereignisse gleichzeitig scharf; das erste, das eintrifft, gewinnt.
        { typeof(EventBasedGateway), new EventBasedGatewayHandler() },
        { typeof(FlowzerTerminateEvent), new TerminateEndEventHandler() },
        { typeof(FlowzerErrorEndEvent), new ErrorEndEventHandler() },
        { typeof(UserTask), new DoNothingFlowNodeHandler() },
        { typeof(ReceiveTask), new DoNothingFlowNodeHandler() },
        { typeof(FlowzerIntermediateMessageCatchEvent), new DoNothingFlowNodeHandler() },
        // Sendende Elemente: intern korrelieren oder — mit Auftragstyp — auf den Worker warten.
        { typeof(FlowzerIntermediateMessageThrowEvent), new MessageThrowHandler() },
        { typeof(FlowzerMessageEndEvent), new MessageThrowHandler() },
        { typeof(SendTask), new MessageThrowHandler() },
        // Ein Throw-Event ohne Ereignisdefinition ist ein Meilenstein: Es laeuft durch und
        // macht den erreichten Punkt im Laufzeitverlauf sichtbar.
        { typeof(IntermediateThrowEvent), new DefaultFlowNodeHandler() },
        { typeof(FlowzerIntermediateSignalCatchEvent), new DoNothingFlowNodeHandler() },
        { typeof(FlowzerIntermediateTimerCatchEvent), new DoNothingFlowNodeHandler() },
        // Eskalation meldet nach aussen und laeuft weiter; nur ein unterbrechender Faenger stoppt den Pfad.
        { typeof(FlowzerIntermediateEscalationThrowEvent), new EscalationThrowHandler() },
        { typeof(FlowzerEscalationEndEvent), new EscalationThrowHandler() },
        // Die Startereignisse eines Event-Subprozesses laufen durch: Ihr Ereignis ist bereits
        // eingetroffen, als die Engine den Event-Subprozess angelegt hat.
        { typeof(FlowzerTimerStartEvent), new DefaultFlowNodeHandler() },
        { typeof(FlowzerSignalStartEvent), new DefaultFlowNodeHandler() },
        { typeof(FlowzerErrorStartEvent), new DefaultFlowNodeHandler() },
        { typeof(FlowzerEscalationStartEvent), new DefaultFlowNodeHandler() },
        { typeof(Process), new DoNothingFlowNodeHandler() },
        { typeof(SubProcess), new ProcessFlowNodeHandler() },
        // Wartet wie ein Service-Task, aber auf eine Kindinstanz statt auf einen Worker.
        { typeof(CallActivity), new CallActivityHandler() },
        // Wartet auf eine Entscheidung — oder, mit Auftragstyp, wie ein Service-Task auf den Worker.
        { typeof(BusinessRuleTask), new BusinessRuleTaskHandler() },
        // {typeof(EventBasedGateway), new EventBasedGatewayHandler()},
        // {typeof(IntermediateCatchEvent), new IntermediateCatchEventHandler()},
        // {typeof(IntermediateThrowEvent), new IntermediateThrowEventHandler()},
        // {typeof(SequenceFlow), new SequenceFlowHandler()},
        // {typeof(FlowNode), new FlowNodeHandler()}
    };
}

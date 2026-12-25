using System.Collections;
using core_engine.Exceptions;
using core_engine.Extensions;

namespace core_engine.Handler;

public class MultiInstanceHandler : DefaultFlowNodeHandler
{
    public override void Execute(InstanceEngine processInstance, Token token)
    {
        var multiInstanceType = GetMultiInstanceType((Activity)token.CurrentBaseElement);
        var childTokens = processInstance.Tokens.Where(t => t.ParentTokenId == token.Id).ToList();

        var multiInstanceTokens =
            GenerateMultiInstanceTokens(token, multiInstanceType, processInstance);

        switch (multiInstanceType)
        {
            case MultiInstanceType.Parallel:
                // Eine leere Liste erzeugt keine Durchläufe und schließt unten sofort ab.
                if (childTokens.Count == 0 && multiInstanceTokens.Count > 0)
                {
                    processInstance.Tokens.AddRange(multiInstanceTokens);
                    return;
                }

                break;

            case MultiInstanceType.Sequential:
                if (childTokens.Count < multiInstanceTokens.Count &&
                    childTokens.All(t => t.State == FlowNodeState.Completed))
                {
                    processInstance.Tokens.Add(multiInstanceTokens[childTokens.Count]);
                    return;
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(token));
        }

        var loopActivity = (Activity)token.CurrentFlowNode!;
        var loopCharacteristics = (MultiInstanceLoopCharacteristics)loopActivity.LoopCharacteristics!;
        
        // Überprüfen der CompletionCondition
        if (loopCharacteristics.CompletionCondition != null &&
            !string.IsNullOrWhiteSpace(loopCharacteristics.CompletionCondition.Body))
        {
            foreach (var childToken in childTokens.Where(t => t.State == FlowNodeState.Completed))
            {
                var completionConditionResult
                    = processInstance.FlowzerConfig.ExpressionHandler.MatchExpression(childToken.Variables!,
                        loopCharacteristics.CompletionCondition!.Body);

                if (!completionConditionResult) continue;
                foreach (var activeChild in childTokens.Where(t => t.State == FlowNodeState.Active))
                {
                    activeChild.State = FlowNodeState.Withdrawn;
                }

                break;
            }
        }
        
        
        
        // Wenn alle ChildTokens abgeschlossen sind, wird die OutputCollection erstellt und gefüllt (ansonsten return).
        
        if (childTokens.Count != multiInstanceTokens.Count ||
            childTokens.Any(t => t.State != FlowNodeState.Completed && t.State != FlowNodeState.Withdrawn)) return;
        
        var outCollection = new List<object?>();
        foreach (var completedToken in childTokens)
        {
            if (!string.IsNullOrEmpty(loopCharacteristics.FlowzerLoopCharacteristics!.OutputElement) && completedToken.OutputData != null)
            {
                outCollection.Add(processInstance.FlowzerConfig.ExpressionHandler.GetValue(completedToken.OutputData,
                    loopCharacteristics.FlowzerLoopCharacteristics!.OutputElement));
            }
            else
            {
                if (completedToken.OutputData != null)
                    outCollection.Add(completedToken.OutputData);
            }
        }
        
        if (loopCharacteristics.FlowzerLoopCharacteristics!.OutputCollection != null)
        {
            // Die erzeugte Collection wird sowohl in den aktuellen Variablen als auch in den Output-Daten
            // des Multi-Instance-Tokens abgelegt. Nur so kann der nachgelagerte Output-Mapping-Pfad beim
            // Abschluss des Parent-Tokens die Werte wieder sauber in den Prozesskontext propagieren.
            token.Variables ??= new Variables();
            token.OutputData ??= new Variables();
            token.Variables!.SetValue(loopCharacteristics.FlowzerLoopCharacteristics!.OutputCollection, outCollection);
            token.OutputData.SetValue(loopCharacteristics.FlowzerLoopCharacteristics!.OutputCollection, outCollection);
        }

        token.State = FlowNodeState.Completing;
    }

    private static MultiInstanceType GetMultiInstanceType(Activity targetFlowNode)
    {
        if (targetFlowNode.LoopCharacteristics is not MultiInstanceLoopCharacteristics loopCharacteristics)
            return MultiInstanceType.None;

        return loopCharacteristics.IsSequential ? MultiInstanceType.Sequential : MultiInstanceType.Parallel;
    }

    private List<Token> GenerateMultiInstanceTokens(Token token, MultiInstanceType sequenceType,
        InstanceEngine processInstance)
    {
        var currentFlowNode = (Activity)token.CurrentFlowNode!;
        var multiInstanceLoopCharacteristics = ((MultiInstanceLoopCharacteristics)currentFlowNode.LoopCharacteristics!);
        var flowzerLoopCharacteristics = multiInstanceLoopCharacteristics.FlowzerLoopCharacteristics!;
        var data = flowzerLoopCharacteristics.InputCollection;

        if (data is not IEnumerable inputCollection)
            throw new FlowzerRuntimeException("InputCollection is not an IEnumerable");

        var ret = new List<Token>();
        var loopCounter = 1;

        foreach (var item in inputCollection)
        {
            Variables dataObj;
            if (string.IsNullOrEmpty(flowzerLoopCharacteristics.InputElement))
            {
                var expandoObject = (Variables?)item?.ToDynamic(true);
                dataObj = expandoObject ?? new Variables();
            }
            else
            {
                var expandoObj = new Variables();
                // Einfache Werte wie Texte und Zahlen sind selbst schon das Element.
                expandoObj.TryAdd(flowzerLoopCharacteristics.InputElement,
                    ExpandoHelper.IsComlexValue(item) ? item.ToDynamic() : item);
                dataObj = expandoObj;
            }

            dataObj.SetValue("loopCounter", loopCounter++);
            var flowNodeWithoutLoop = currentFlowNode with { LoopCharacteristics = null };
            var newToken =
                new Token
                {
                    CurrentBaseElement =
                        flowNodeWithoutLoop.ApplyResolveExpression<FlowNode>(
                            processInstance.FlowzerConfig.ExpressionHandler.ResolveString,
                            processInstance.GetProcessToken(token).Variables!), //ist das korrekt? muss hier nicht eine gemerged menge alle "effektiven" variablen angegeben werden?
                    ActiveBoundaryEvents = processInstance.Process
                        .FlowElements
                        .OfType<BoundaryEvent>()
                        .Where(b => b.AttachedToRef.Id == flowNodeWithoutLoop.Id)
                        .Select(b => b.ApplyResolveExpression<BoundaryEvent>(
                            processInstance.FlowzerConfig.ExpressionHandler.ResolveString,
                            processInstance.GetProcessToken(token).Variables!)).ToList(),
                    Variables = dataObj,
                    ParentTokenId = token.Id,
                    ProcessInstanceId = token.ProcessInstanceId,
                };
            ret.Add(newToken);

            if (multiInstanceLoopCharacteristics.CompletionCondition?.Body != null && sequenceType != MultiInstanceType.Parallel)
            {
                var completionCondition = multiInstanceLoopCharacteristics.CompletionCondition.Body;
                var completionConditionValue =
                    processInstance.FlowzerConfig.ExpressionHandler.MatchExpression(dataObj, completionCondition);
                if (completionConditionValue)
                    break;
            }
        }

        return ret;
    }
}

using System.Dynamic;
using BPMN.Common;
using BPMN.Events;
using Flowzer.Shared;
using FluentAssertions;
using FluentAssertions.Execution;
using Model;
using core_engine.Exceptions;
using Task = System.Threading.Tasks.Task;

namespace core_engine_tests;

public class EngineTest
{
    // Testzweck: Prüft den einfachen Start-/ServiceTask-/Ende-Happy-Path inklusive Variablenrückgabe.
    [Test]
    public async Task StartStopWithVariables()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("StartStopWithVariables.bpmn");

        //should wait for service task
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);

        //should have one active service task
        var serviceTaskToken = instanceEngine.GetActiveServiceTasks().ToArray().First();
        var serviceTask = serviceTaskToken.CurrentFlowNode as ServiceTask;
        serviceTask?.Id.Should().Be("ServiceTask_1");

        //inject service result
        var variables = (ExpandoObject?)new
        {
            ServiceResult = "World123"
        }.ToDynamic();
        instanceEngine.HandleTaskResult(serviceTaskToken.Id, variables);
        
        using (new AssertionScope())
        {
            instanceEngine.Tokens.Should().HaveCount(4);
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            //check if global variable is set
            instanceEngine.MasterToken.Variables.GetValue<string>("GlobalResult").Should().Be("World123");
        }
    }

    // Testzweck: Prüft Input-/Output-Mappings zwischen Token-Variablen und Prozessvariablen.
    [Test]
    public async Task VariableMappingTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("VariablesTest.bpmn");

        //should have one active service task
        var serviceTaskToken = instanceEngine.GetActiveServiceTasks().ToArray().First();


        serviceTaskToken.Variables!.GetValue<string>("Firstname").Should().Be("Lukas");

        var variables = (ExpandoObject)new
        {
            Out = new
            {
                Firstname = "LukasNeu"
            }
        }.ToDynamic()!;
        instanceEngine.HandleTaskResult(serviceTaskToken.Id, variables);

        //check if global variable is set
        instanceEngine.MasterToken.Variables.GetValue<string>("Order.Address.NewFirstname").Should().Be("LukasNeu");
    }


    // Testzweck: Prüft, dass bedingte Sequenzflüsse nur den erwarteten Zielpfad aktivieren.
    [Test]
    public async Task ConditionalSequenceFlowTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("ConditionalSequenceFlow.bpmn");
        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            instanceEngine.Tokens.Should().HaveCount(4);
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode?.Name == "ShouldReached").Should().Be(1);
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode?.Name == "ShouldNotReached").Should().Be(0);
        }
    }

    // Testzweck: Prüft das Zusammenführen eines einfachen parallelen Gateway-Pfads.
    [Test]
    public async Task ParallelGatewayTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("GatewayJoin.bpmn");
        Helper.DoTestServiceThings(instanceEngine);

        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);

        var endEventTokens = instanceEngine.Tokens.Where(t => t.CurrentFlowNode is EndEvent).ToList();

        endEventTokens.Should().ContainSingle();
    }


    // Testzweck: Prüft ein komplexeres Parallel-Gateway-Szenario mit mehreren Join-Zuständen.
    [Test]
    public async Task ParallelGatewayComplexTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("GatewayJoinComplex.bpmn");
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);

        var tokensAtParallelGateway =
            instanceEngine.ActiveTokens.Where(x => x.CurrentBaseElement.Id == "ParallelGateway").ToArray();
        using (new AssertionScope())
        {
            tokensAtParallelGateway.Should().ContainSingle();
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode is EndEvent).Should().Be(0);
        }


        //do step1
        instanceEngine.HandleServiceTaskResult("step1");
        tokensAtParallelGateway =
            instanceEngine.ActiveTokens.Where(x => x.CurrentBaseElement.Id == "ParallelGateway").ToArray();
        using (new AssertionScope())
        {
           tokensAtParallelGateway.Should().HaveCount(2);
           tokensAtParallelGateway.All(x =>
                x.LastSequenceFlow?.Id == tokensAtParallelGateway.First().LastSequenceFlow?.Id).Should().BeTrue();
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode is EndEvent).Should().Be(0);
        }


        //do step2
        instanceEngine.HandleServiceTaskResult("step2");
        tokensAtParallelGateway =
            instanceEngine.ActiveTokens.Where(x => x.CurrentBaseElement.Id == "ParallelGateway").ToArray();
        using (new AssertionScope())
        {
            tokensAtParallelGateway.Should().ContainSingle();
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode is EndEvent).Should().Be(1);
        }


        //do step3
        instanceEngine.HandleServiceTaskResult("step3");
        using (new AssertionScope())
        {
            instanceEngine.ActiveTokens.Should().BeEmpty();
            instanceEngine.Tokens.Count(t => t.CurrentFlowNode is EndEvent).Should().Be(2);

            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
        }
    }

    // Testzweck: Prüft, dass ein exklusives Gateway genau den erwarteten Pfad auswählt.
    [Test]
    public async Task ExklusiveGatewayTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("ExklusiveGateway.bpmn");
        Assert.Multiple(() =>
        {
            Assert.That(instanceEngine.ProcessInstanceState, Is.EqualTo(ProcessInstanceState.Completed));
            Assert.That(instanceEngine.Tokens.Count(t => t.CurrentFlowNode?.Name == "ShouldReached"),
                Is.EqualTo(1));
            Assert.That(instanceEngine.Tokens.Count(t => t.CurrentFlowNode?.Name == "ShouldNotReached"),
                Is.EqualTo(0));
        });
    }

    // Testzweck: Prüft den Unterschied zwischen normalem Endereignis und Terminate-End-Event.
    [Test]
    public async Task TerminateEndEventTest()
    {
        const string filename = "TerminateEndEvent.bpmn";
        var instanceEngine = await Helper.StartFirstProcessOfFile(filename);
        Assert.That(instanceEngine.ProcessInstanceState, Is.EqualTo(ProcessInstanceState.Waiting));
        instanceEngine.HandleServiceTaskResult("stepEnd");
        Assert.Multiple(() =>
        {
            Assert.That(instanceEngine.ProcessInstanceState, Is.EqualTo(ProcessInstanceState.Waiting));
            Assert.That(instanceEngine.ActiveTokens.Count, Is.EqualTo(2));
        });

        instanceEngine = await Helper.StartFirstProcessOfFile(filename);
        Assert.That(instanceEngine.ProcessInstanceState, Is.EqualTo(ProcessInstanceState.Waiting));
        instanceEngine.HandleServiceTaskResult("stepTerminate");
        Assert.Multiple(() =>
        {
            Assert.That(instanceEngine.ProcessInstanceState, Is.EqualTo(ProcessInstanceState.Terminated));
            Assert.That(instanceEngine.ActiveTokens.Count, Is.EqualTo(0));
        });
    }

    // Testzweck: Deckt den Fall „Handle Error Should Fail Instance Without Throwing Not Implemented Exception“ ab.
    [Test]
    public async Task HandleError_ShouldFailInstanceWithoutThrowingNotImplementedException()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("SimpleService.bpmn");

        var action = () => instanceEngine.HandleError("ServiceFailure", "SERVICE_ERROR", "Boom");

        action.Should().NotThrow();

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Failed);
            instanceEngine.IsFinished.Should().BeTrue();
            instanceEngine.Tokens.Where(token => token.State == FlowNodeState.Failed).Should().NotBeEmpty();
            instanceEngine.ActiveTokens.Should().BeEmpty();
        }
    }

    // Testzweck: Eine Eskalation ohne Fänger lässt die Instanz weiterlaufen; sie wird nur
    // als unbehandelt vermerkt.
    [Test]
    public async Task HandleEscalation_WithoutCatcher_ShouldKeepTheInstanceRunning()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("SimpleService.bpmn");

        var action = () => instanceEngine.HandleEscalation("ESCALATION_CODE");

        action.Should().NotThrow();

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            instanceEngine.IsFinished.Should().BeFalse();
            instanceEngine.Tokens.Should().NotContain(token => token.State == FlowNodeState.Failed);
            instanceEngine.UnhandledEscalations.Should().ContainSingle()
                .Which.EscalationCode.Should().Be("ESCALATION_CODE");
        }
    }

    // Testzweck: Deckt den Fall „Handle Error On Completed Instance Should Keep Completed State“ ab.
    [Test]
    public async Task HandleError_OnCompletedInstance_ShouldKeepCompletedState()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("StartStopWithVariables.bpmn");
        var serviceTaskToken = instanceEngine.GetActiveServiceTasks().Single();

        var variables = (ExpandoObject?)new
        {
            ServiceResult = "World123"
        }.ToDynamic();
        instanceEngine.HandleTaskResult(serviceTaskToken.Id, variables);

        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);

        var action = () => instanceEngine.HandleError("ServiceFailure", "SERVICE_ERROR", "Boom");

        action.Should().NotThrow();

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            instanceEngine.IsFinished.Should().BeTrue();
            instanceEngine.Tokens.Should().OnlyContain(token => token.State == FlowNodeState.Completed);
        }
    }

    // Testzweck: Deckt den Fall „Handle Escalation On Completed Instance Should Keep Completed State“ ab.
    [Test]
    public async Task HandleEscalation_OnCompletedInstance_ShouldKeepCompletedState()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("StartStopWithVariables.bpmn");
        var serviceTaskToken = instanceEngine.GetActiveServiceTasks().Single();

        var variables = (ExpandoObject?)new
        {
            ServiceResult = "World123"
        }.ToDynamic();
        instanceEngine.HandleTaskResult(serviceTaskToken.Id, variables);

        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);

        var action = () => instanceEngine.HandleEscalation("ESCALATION_CODE");

        action.Should().NotThrow();

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            instanceEngine.IsFinished.Should().BeTrue();
            instanceEngine.Tokens.Should().OnlyContain(token => token.State == FlowNodeState.Completed);
        }
    }

    // Testzweck: Prüft parallele Multi-Instance-Ausführung inklusive Ergebnisaggregation und Reihenfolge.
    [Test]
    public async Task ParallelTaskTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("ParallelFlowTest.bpmn");
        var activeTokens = instanceEngine.GetActiveServiceTasks().Where(x => x.CurrentFlowNode?.Name == "Test")
            .ToArray();
        activeTokens.Should().HaveCount(3); // ein Auftrag je Mitarbeiter, keiner für den Körper
        using(new AssertionScope())
        {
            var vornamen = activeTokens
                .Where(x => x.CurrentFlowNode is Activity { LoopCharacteristics: null })
                .Select(t => (string?) t.Variables?.GetValue("Person")?.GetValue("Vorname"))
                .ToArray();
            vornamen.Should().Contain(["Lukas", "Christian", "Max"]);
        }

        var activeTokensWithoutLoop = activeTokens
            .Where(x => x.CurrentFlowNode is Activity { LoopCharacteristics: null }).ToArray();

        int[] order = [2, 0, 1];
        foreach (var i in order)
        {
            var activeToken = activeTokensWithoutLoop[i];
            var data = new ExpandoObject();
            data.SetValue("OutProperty", activeToken.Variables.GetValue("Person"));
            instanceEngine.HandleTaskResult(activeToken.Id, data);
            instanceEngine.ProcessInstanceState.Should().Be(
                i == 1 // Letzter Eintrag in der Liste
                    ? ProcessInstanceState.Completed
                    : ProcessInstanceState.Waiting);
        }
        
        var multiInstanceToken = instanceEngine.Tokens.Single(t => t.CurrentFlowNode is Activity
        {
            LoopCharacteristics: MultiInstanceLoopCharacteristics
        });
        var outList = (List<object>?)instanceEngine.MasterToken.Variables.GetValue("MitarbeiterOut");
        outList.Should().HaveCount(3);
        
        using(new AssertionScope())
        {
            ((List<object>?)multiInstanceToken.OutputData?.GetValue("MitarbeiterOut")).Should().HaveCount(3);
            //check if the order is correct
            outList.Should().NotBeNull();
            outList!.Select(x => x.GetValue("Vorname")?.ToString()).Should()
                .ContainInOrder(["Lukas", "Christian", "Max"]);
            instanceEngine.Tokens.Should().OnlyContain(x => x.State == FlowNodeState.Completed);
        }
        // Assert.Multiple(() =>
        // {
        //     Assert.That(outList.SingleOrDefault(x => x.GetValue("Vorname")?.ToString() == "Lukas"), Is.Not.Null);
        //     Assert.That(outList.SingleOrDefault(x => x.GetValue("Vorname")?.ToString() == "Christian"), Is.Not.Null);
        //     Assert.That(outList.SingleOrDefault(x => x.GetValue("Vorname")?.ToString() == "Max"), Is.Not.Null);
        //
        //     //check if the order is correct
        //     Assert.That(outList.IndexOf(outList.Single(x => x.GetValue("Vorname")?.ToString() == "Lukas")),
        //         Is.EqualTo(0));
        //     Assert.That(outList.IndexOf(outList.Single(x => x.GetValue("Vorname")?.ToString() == "Christian")),
        //         Is.EqualTo(1));
        //     Assert.That(outList.IndexOf(outList.Single(x => x.GetValue("Vorname")?.ToString() == "Max")),
        //         Is.EqualTo(2));
        //
        //     Assert.That(instanceEngine.Instance.Tokens.All(x => x.State == FlowNodeState.Completed));
        // });
    }

    // Testzweck: Prüft sequentielle Multi-Instance-Ausführung inklusive Ergebnisaggregation.
    [Test]
    public async Task SequentialTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("SequentialTest.bpmn");
        
        
        var index = 0;
        while (index < 100) // Endlosschleife verhindern
        {
            var sequenzialChildToken = instanceEngine.GetActiveServiceTasks()
                .Where(x => x.CurrentFlowNode?.Name == "Test" 
                            && x.ParentTokenId is not null 
                            && x.ParentTokenId != instanceEngine.MasterToken.Id 
                            && x.State == FlowNodeState.Active)
                .ToArray();
            if (sequenzialChildToken.Length == 0)
                break;

            using (new AssertionScope())
            {
                instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
                sequenzialChildToken.Should().ContainSingle();
            }
            
            var token = sequenzialChildToken[0];
            var data = new ExpandoObject();
            data.SetValue("OutProperty", token.Variables.GetValue("Person"));
            instanceEngine.HandleTaskResult(token.Id, data);
            index++;
        }

        using (new AssertionScope())
        {
            index.Should().Be(3);
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
        }

        var multiInstanceToken = instanceEngine.Tokens.Single(t => t.CurrentFlowNode is Activity
        {
            LoopCharacteristics: MultiInstanceLoopCharacteristics
        });
        var outList = (List<object>)instanceEngine.MasterToken.Variables.GetValue("MitarbeiterOut")!;
        outList.Should().HaveCount(3);
        using(new AssertionScope())
        {
            ((List<object>?)multiInstanceToken.OutputData?.GetValue("MitarbeiterOut")).Should().HaveCount(3);
            //check if the order is correct
            outList.Select(x => x.GetValue("Vorname")?.ToString()).Should()
                .ContainInOrder(["Lukas", "Christian", "Max"]);
            instanceEngine.Tokens.Should().OnlyContain(x => x.State == FlowNodeState.Completed);
        }
    }

    // Testzweck: Prüft Multi-Instance-Ausführung mit Completion Condition und vorzeitigem Abschluss.
    [Test]
    public async Task ParallelTaskWithCompletionConditionTest()
    {
        var instanceEngine = await Helper.StartFirstProcessOfFile("ParallelFlowWithCompletingConditionTest.bpmn");
        var activeUserTokens = instanceEngine.GetActiveUserTasks().ToArray();

        var multiInstanceToken = instanceEngine.Tokens.SingleOrDefault(x => x.CurrentFlowNode is Activity
        {
            LoopCharacteristics: MultiInstanceLoopCharacteristics
        });
        var lukasTask = activeUserTokens.SingleOrDefault(x => x.Variables?.GetValue("Person.Vorname")?.ToString() == "Lukas");
        var christianTask = activeUserTokens.SingleOrDefault(x => x.Variables?.GetValue("Person.Vorname")?.ToString() == "Christian");
        var maxTask = activeUserTokens.SingleOrDefault(x => x.Variables?.GetValue("Person.Vorname")?.ToString() == "Max");
        
        using (new AssertionScope())
        {
            activeUserTokens.Should().HaveCount(3);
            multiInstanceToken.Should().NotBeNull();
            lukasTask.Should().NotBeNull();
            christianTask.Should().NotBeNull();
            maxTask.Should().NotBeNull();
            
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
        }

        instanceEngine.HandleTaskResult(lukasTask!.Id, new {HatZeit = false}.ToExpando());
        using (new AssertionScope())
        {
            instanceEngine.GetActiveUserTasks().Should().HaveCount(2);
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            var zeitInfo = multiInstanceToken!.Variables.GetValue("MitarbeiterZeitInfo");
            zeitInfo.Should().BeNull();
        }
        
        instanceEngine.HandleTaskResult(christianTask!.Id, new {HatZeit = true}.ToExpando());
        using (new AssertionScope())
        {
            instanceEngine.GetActiveUserTasks().Should().HaveCount(0);
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            var zeitInfo = multiInstanceToken!.Variables.GetValue("MitarbeiterZeitInfo");
            zeitInfo.Should().NotBeNull();
        }
        
    }
    
    // Testzweck: Prüft, dass ein einfacher Timer-Start eine plausible Fälligkeit und Wiederholungszahl liefert.
    [Test]
    public async Task SimpleTimerTest()
    {
        var model = await ModelParser.ParseModel(File.Open("embeddings/SimpleTimerEvent.bpmn", FileMode.Open));
        var process = model.GetProcesses();
        var processEngine = Helper.CreateProcessEngine(process.First());
        var activeTimers = processEngine.ActiveTimers.ToArray();
        var timerSubscription = processEngine.ActiveTimerSubscriptions.Should().ContainSingle().Subject;
        activeTimers.Should().HaveCount(1);
        var dueDate = activeTimers.Single();
        var remainingTime = dueDate - DateTime.UtcNow;
        using (new AssertionScope())
        {
            remainingTime.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
            remainingTime.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(2.5));
            timerSubscription.RemainingOccurrences.Should().Be(10);
        }
    }

    // Testzweck: Deckt den Fall „Timer Start Event Should Start Process When Due“ ab.
    [Test]
    public void TimerStartEvent_ShouldStartProcessWhenDue()
    {
        var processEngine = CreateProcessEngineFromXml("""
                                                     <?xml version="1.0" encoding="UTF-8"?>
                                                     <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                                                       xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                                                                       xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                                                       id="Definitions_TimerStart"
                                                                       targetNamespace="http://bpmn.io/schema/bpmn">
                                                       <bpmn:process id="Process_TimerStart" isExecutable="true">
                                                         <bpmn:startEvent id="StartEvent_1">
                                                           <bpmn:outgoing>Flow_1</bpmn:outgoing>
                                                           <bpmn:timerEventDefinition id="TimerDefinition_1">
                                                             <bpmn:timeDuration xsi:type="bpmn:tFormalExpression">PT2S</bpmn:timeDuration>
                                                           </bpmn:timerEventDefinition>
                                                         </bpmn:startEvent>
                                                         <bpmn:serviceTask id="ServiceTask_1" name="Wait for worker">
                                                           <bpmn:extensionElements>
                                                             <zeebe:taskDefinition type="timer-start-step" />
                                                           </bpmn:extensionElements>
                                                           <bpmn:incoming>Flow_1</bpmn:incoming>
                                                           <bpmn:outgoing>Flow_2</bpmn:outgoing>
                                                         </bpmn:serviceTask>
                                                         <bpmn:endEvent id="EndEvent_1">
                                                           <bpmn:incoming>Flow_2</bpmn:incoming>
                                                         </bpmn:endEvent>
                                                         <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_1" targetRef="ServiceTask_1" />
                                                         <bpmn:sequenceFlow id="Flow_2" sourceRef="ServiceTask_1" targetRef="EndEvent_1" />
                                                       </bpmn:process>
                                                     </bpmn:definitions>
                                                     """);

        var dueDate = processEngine.ActiveTimers.Single();

        var instances = processEngine.HandleTime(dueDate.AddMilliseconds(50));

        using (new AssertionScope())
        {
            instances.Should().ContainSingle();
            instances.Single().ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            instances.Single().GetActiveServiceTasks().Select(token => ((ServiceTask)token.CurrentBaseElement).Implementation)
                .Should()
                .ContainSingle("timer-start-step");
            processEngine.ActiveTimers.Should().BeEmpty();
        }
    }

    // Testzweck: Deckt den Fall „Recurring Timer Start Event Should Reschedule After First Trigger“ ab.
    [Test]
    public void RecurringTimerStartEvent_ShouldRescheduleAfterFirstTrigger()
    {
        var processEngine = CreateProcessEngineFromXml(CreateRecurringTimerStartXml(repetitionToken: "R3"));

        var initialSubscription = processEngine.ActiveTimerSubscriptions.Should().ContainSingle().Subject;

        var instances = processEngine.HandleTime(initialSubscription.DueAt.AddMilliseconds(50));

        var nextSubscription = processEngine.ActiveTimerSubscriptions.Should().ContainSingle().Subject;
        using (new AssertionScope())
        {
            instances.Should().ContainSingle();
            initialSubscription.RemainingOccurrences.Should().Be(3);
            nextSubscription.RemainingOccurrences.Should().Be(2);
            nextSubscription.DueAt.Should().BeCloseTo(initialSubscription.DueAt.AddSeconds(2), TimeSpan.FromMilliseconds(250));
        }
    }

    // Testzweck: Deckt den Fall „Recurring Timer Start Event Should Catch Up Missed Occurrences And Keep Next Due Date“ ab.
    [Test]
    public void RecurringTimerStartEvent_ShouldCatchUpMissedOccurrencesAndKeepNextDueDate()
    {
        var processEngine = CreateProcessEngineFromXml(CreateRecurringTimerStartXml(repetitionToken: "R3"));

        var initialSubscription = processEngine.ActiveTimerSubscriptions.Should().ContainSingle().Subject;
        var catchUpTime = initialSubscription.DueAt.AddSeconds(2).AddMilliseconds(50);

        var instances = processEngine.HandleTime(catchUpTime);

        var nextSubscription = processEngine.ActiveTimerSubscriptions.Should().ContainSingle().Subject;
        using (new AssertionScope())
        {
            instances.Should().HaveCount(2);
            nextSubscription.RemainingOccurrences.Should().Be(1);
            nextSubscription.DueAt.Should().BeCloseTo(initialSubscription.DueAt.AddSeconds(4), TimeSpan.FromMilliseconds(250));
        }
    }

    // Testzweck: Deckt den Fall „Recurring Timer Start Event Should Reject Non Positive Repeat Intervals“ ab.
    [Test]
    public void RecurringTimerStartEvent_ShouldRejectNonPositiveRepeatIntervals()
    {
        Action act = () => CreateProcessEngineFromXml("""
                                                      <?xml version="1.0" encoding="UTF-8"?>
                                                      <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                                                        xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                                                        id="Definitions_InvalidRecurringTimerStart"
                                                                        targetNamespace="http://bpmn.io/schema/bpmn">
                                                        <bpmn:process id="Process_InvalidRecurringTimerStart" isExecutable="true">
                                                          <bpmn:startEvent id="StartEvent_Timer">
                                                            <bpmn:outgoing>Flow_1</bpmn:outgoing>
                                                            <bpmn:timerEventDefinition id="TimerDefinition_1">
                                                              <bpmn:timeCycle xsi:type="bpmn:tFormalExpression">R3/PT0S</bpmn:timeCycle>
                                                            </bpmn:timerEventDefinition>
                                                          </bpmn:startEvent>
                                                          <bpmn:endEvent id="EndEvent_1">
                                                            <bpmn:incoming>Flow_1</bpmn:incoming>
                                                          </bpmn:endEvent>
                                                          <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_Timer" targetRef="EndEvent_1" />
                                                        </bpmn:process>
                                                      </bpmn:definitions>
                                                      """);

        act.Should()
            .Throw<ModelValidationException>()
            .WithMessage("*positive ISO-8601 duration interval*");
    }

    // Testzweck: Deckt den Fall „Intermediate Timer Catch Event Should Stay Active And Expose Due Date“ ab.
    [Test]
    public void IntermediateTimerCatchEvent_ShouldStayActiveAndExposeDueDate()
    {
        var instanceEngine = StartProcessFromXml("""
                                               <?xml version="1.0" encoding="UTF-8"?>
                                               <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                                                 id="Definitions_TimerCatch"
                                                                 targetNamespace="http://bpmn.io/schema/bpmn">
                                                 <bpmn:process id="Process_TimerCatch" isExecutable="true">
                                                   <bpmn:startEvent id="StartEvent_1">
                                                     <bpmn:outgoing>Flow_1</bpmn:outgoing>
                                                   </bpmn:startEvent>
                                                   <bpmn:intermediateCatchEvent id="TimerCatch_1">
                                                     <bpmn:incoming>Flow_1</bpmn:incoming>
                                                     <bpmn:outgoing>Flow_2</bpmn:outgoing>
                                                     <bpmn:timerEventDefinition id="TimerDefinition_1">
                                                       <bpmn:timeDuration xsi:type="bpmn:tFormalExpression">PT5S</bpmn:timeDuration>
                                                     </bpmn:timerEventDefinition>
                                                   </bpmn:intermediateCatchEvent>
                                                   <bpmn:endEvent id="EndEvent_1">
                                                     <bpmn:incoming>Flow_2</bpmn:incoming>
                                                   </bpmn:endEvent>
                                                   <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_1" targetRef="TimerCatch_1" />
                                                   <bpmn:sequenceFlow id="Flow_2" sourceRef="TimerCatch_1" targetRef="EndEvent_1" />
                                                 </bpmn:process>
                                               </bpmn:definitions>
                                               """);

        var activeTimers = ((ICatchHandler)instanceEngine).ActiveTimers;
        var timerToken = instanceEngine.ActiveTokens.Single(token => token.CurrentFlowNode?.Id == "TimerCatch_1");

        using (new AssertionScope())
        {
            activeTimers.Should().ContainSingle();
            activeTimers.Single().Should().BeCloseTo(timerToken.LastStateChangeTime.AddSeconds(5), TimeSpan.FromMilliseconds(250));
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            instanceEngine.ActiveTokens
                .Count(token => token.CurrentFlowNode != null && token.CurrentFlowNode.Id == "TimerCatch_1")
                .Should()
                .Be(1);
        }
    }

    // Testzweck: Deckt den Fall „Intermediate Timer Catch Event Should Continue When Due“ ab.
    [Test]
    public void IntermediateTimerCatchEvent_ShouldContinueWhenDue()
    {
        var instanceEngine = StartProcessFromXml("""
                                               <?xml version="1.0" encoding="UTF-8"?>
                                               <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                                                 xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                                                 id="Definitions_TimerCatch_Continue"
                                                                 targetNamespace="http://bpmn.io/schema/bpmn">
                                                 <bpmn:process id="Process_TimerCatch_Continue" isExecutable="true">
                                                   <bpmn:startEvent id="StartEvent_1">
                                                     <bpmn:outgoing>Flow_1</bpmn:outgoing>
                                                   </bpmn:startEvent>
                                                   <bpmn:intermediateCatchEvent id="TimerCatch_1">
                                                     <bpmn:incoming>Flow_1</bpmn:incoming>
                                                     <bpmn:outgoing>Flow_2</bpmn:outgoing>
                                                     <bpmn:timerEventDefinition id="TimerDefinition_1">
                                                       <bpmn:timeDuration xsi:type="bpmn:tFormalExpression">PT5S</bpmn:timeDuration>
                                                     </bpmn:timerEventDefinition>
                                                   </bpmn:intermediateCatchEvent>
                                                   <bpmn:endEvent id="EndEvent_1">
                                                     <bpmn:incoming>Flow_2</bpmn:incoming>
                                                   </bpmn:endEvent>
                                                   <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_1" targetRef="TimerCatch_1" />
                                                   <bpmn:sequenceFlow id="Flow_2" sourceRef="TimerCatch_1" targetRef="EndEvent_1" />
                                                 </bpmn:process>
                                               </bpmn:definitions>
                                               """);

        var timerToken = instanceEngine.ActiveTokens.Single(token => token.CurrentFlowNode?.Id == "TimerCatch_1");

        instanceEngine.HandleTime(timerToken.LastStateChangeTime.AddSeconds(5).AddMilliseconds(50));

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            ((ICatchHandler)instanceEngine).ActiveTimers.Should().BeEmpty();
            instanceEngine.ActiveTokens.Should().BeEmpty();
            instanceEngine.Tokens.Count(token => token.CurrentFlowNode is EndEvent).Should().Be(1);
        }
    }

    // Testzweck: Deckt den Fall „Boundary Timer Event Should Interrupt Activity And Complete Boundary Path When Due“ ab.
    [Test]
    public void BoundaryTimerEvent_ShouldInterruptActivityAndCompleteBoundaryPathWhenDue()
    {
        var instanceEngine = StartProcessFromXml(CreateBoundaryTimerProcessXml(cancelActivity: true));

        var serviceTaskToken = instanceEngine.GetActiveServiceTasks().Should().ContainSingle().Subject;
        var timerSubscription = ((ICatchHandler)instanceEngine).ActiveTimerSubscriptions
            .Should()
            .ContainSingle(subscription => subscription.Kind == TimerSubscriptionKind.BoundaryEvent)
            .Subject;

        using (new AssertionScope())
        {
            timerSubscription.FlowNodeId.Should().Be("BoundaryTimer_1");
            timerSubscription.TokenId.Should().Be(serviceTaskToken.Id);
            timerSubscription.DueAt.Should().BeCloseTo(serviceTaskToken.LastStateChangeTime.AddSeconds(5), TimeSpan.FromMilliseconds(250));
        }

        instanceEngine.HandleTime(timerSubscription.DueAt.AddMilliseconds(50));

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            instanceEngine.ActiveTokens.Should().BeEmpty();
            ((ICatchHandler)instanceEngine).ActiveTimerSubscriptions.Should().BeEmpty();
            instanceEngine.Tokens.Should().Contain(token =>
                token.CurrentFlowNode != null &&
                token.CurrentFlowNode.Id == "ServiceTask_1" &&
                token.State == FlowNodeState.Withdrawn);
            instanceEngine.Tokens.Should().Contain(token =>
                token.CurrentFlowNode != null &&
                token.CurrentFlowNode.Id == "BoundaryTimer_1" &&
                token.State == FlowNodeState.Completed);
        }
    }

    // Testzweck: Deckt den Fall „Boundary Timer Event Should Trigger Only Once For Non Interrupting Boundary Timer“ ab.
    [Test]
    public void BoundaryTimerEvent_ShouldTriggerOnlyOnceForNonInterruptingBoundaryTimer()
    {
        var instanceEngine = StartProcessFromXml(CreateBoundaryTimerProcessXml(cancelActivity: false));

        var timerSubscription = ((ICatchHandler)instanceEngine).ActiveTimerSubscriptions
            .Should()
            .ContainSingle(subscription => subscription.Kind == TimerSubscriptionKind.BoundaryEvent)
            .Subject;

        instanceEngine.HandleTime(timerSubscription.DueAt.AddMilliseconds(50));

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            instanceEngine.GetActiveServiceTasks()
                .Select(token => ((ServiceTask)token.CurrentBaseElement).Implementation)
                .Should()
                .BeEquivalentTo(["main-step", "boundary-step"]);
            ((ICatchHandler)instanceEngine).ActiveTimerSubscriptions.Should().BeEmpty();
        }

        var tokenCountAfterFirstFire = instanceEngine.Tokens.Count;
        instanceEngine.HandleTime(timerSubscription.DueAt.AddSeconds(10));

        using (new AssertionScope())
        {
            instanceEngine.Tokens.Should().HaveCount(tokenCountAfterFirstFire);
            instanceEngine.GetActiveServiceTasks()
                .Select(token => ((ServiceTask)token.CurrentBaseElement).Implementation)
                .Should()
                .BeEquivalentTo(["main-step", "boundary-step"]);
        }

        var boundaryServiceTaskToken = instanceEngine.GetActiveServiceTasks()
            .Single(token => ((ServiceTask)token.CurrentBaseElement).Implementation == "boundary-step");
        var mainServiceTaskToken = instanceEngine.GetActiveServiceTasks()
            .Single(token => ((ServiceTask)token.CurrentBaseElement).Implementation == "main-step");

        instanceEngine.HandleTaskResult(boundaryServiceTaskToken.Id, null);
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);

        instanceEngine.HandleTaskResult(mainServiceTaskToken.Id, null);

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
            instanceEngine.ActiveTokens.Should().BeEmpty();
        }
    }

    // Testzweck: Deckt den Fall „Cancel Should Terminate Waiting Instance And Clear Active Tasks“ ab.
    [Test]
    public void Cancel_ShouldTerminateWaitingInstanceAndClearActiveTasks()
    {
        var instanceEngine = StartProcessFromXml("""
                                               <?xml version="1.0" encoding="UTF-8"?>
                                               <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                                                 xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                                                                 id="Definitions_UserTask"
                                                                 targetNamespace="http://bpmn.io/schema/bpmn">
                                                 <bpmn:process id="Process_UserTask" isExecutable="true">
                                                   <bpmn:startEvent id="StartEvent_1">
                                                     <bpmn:outgoing>Flow_1</bpmn:outgoing>
                                                   </bpmn:startEvent>
                                                   <bpmn:userTask id="UserTask_1" name="Review">
                                                     <bpmn:extensionElements>
                                                       <zeebe:formDefinition formId="cancel-form" />
                                                     </bpmn:extensionElements>
                                                     <bpmn:incoming>Flow_1</bpmn:incoming>
                                                     <bpmn:outgoing>Flow_2</bpmn:outgoing>
                                                   </bpmn:userTask>
                                                   <bpmn:endEvent id="EndEvent_1">
                                                     <bpmn:incoming>Flow_2</bpmn:incoming>
                                                   </bpmn:endEvent>
                                                   <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_1" targetRef="UserTask_1" />
                                                   <bpmn:sequenceFlow id="Flow_2" sourceRef="UserTask_1" targetRef="EndEvent_1" />
                                                 </bpmn:process>
                                               </bpmn:definitions>
                                               """);

        instanceEngine.Cancel();

        using (new AssertionScope())
        {
            instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Terminated);
            instanceEngine.GetActiveUserTasks().Should().BeEmpty();
            instanceEngine.ActiveTokens.Should().BeEmpty();
            instanceEngine.Tokens.Any(token =>
                    token.CurrentFlowNode != null &&
                    token.CurrentFlowNode.Id == "UserTask_1" &&
                    token.State == FlowNodeState.Terminated)
                .Should()
                .BeTrue();
            instanceEngine.MasterToken.State.Should().Be(FlowNodeState.Terminated);
        }
    }
    
    // Testzweck: Prüft die Ausführung mehrerer Subprozess-Ebenen innerhalb derselben Instanz.
    [Test]
    public async Task SubProcessTest()
    {
        var model = await ModelParser.ParseModel(File.Open("embeddings/SubProcess.bpmn", FileMode.Open));
        var process = model.GetProcesses().Single();
        var instanceEngine = Helper.CreateProcessEngine(process).StartProcess();
        
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
        instanceEngine.Tokens.Should().HaveCount(5);
        
        instanceEngine.HandleServiceTaskResult("sub1_step1");
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
        instanceEngine.Tokens.Should().HaveCount(9);
        
        instanceEngine.HandleServiceTaskResult("sub2_step1");
        instanceEngine.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
        instanceEngine.Tokens.Should().HaveCount(12);
    }

    private static InstanceEngine StartProcessFromXml(string xml)
    {
        var process = ModelParser.ParseModel(xml).GetProcesses().Single();
        return Helper.CreateProcessEngine(process).StartProcess();
    }

    private static ProcessEngine CreateProcessEngineFromXml(string xml)
    {
        var process = ModelParser.ParseModel(xml).GetProcesses().Single();
        return Helper.CreateProcessEngine(process);
    }

    private static string CreateBoundaryTimerProcessXml(bool cancelActivity)
    {
        var cancelActivityAttribute = cancelActivity ? string.Empty : " cancelActivity=\"false\"";
        var boundaryTarget = cancelActivity ? "EndEvent_Boundary" : "ServiceTask_Boundary";
        var boundaryTargetDefinition = cancelActivity
            ? """
              <bpmn:endEvent id="EndEvent_Boundary">
                <bpmn:incoming>Flow_3</bpmn:incoming>
              </bpmn:endEvent>
              """
            : """
              <bpmn:serviceTask id="ServiceTask_Boundary" name="Boundary worker">
                <bpmn:extensionElements>
                  <zeebe:taskDefinition type="boundary-step" />
                </bpmn:extensionElements>
                <bpmn:incoming>Flow_3</bpmn:incoming>
                <bpmn:outgoing>Flow_4</bpmn:outgoing>
              </bpmn:serviceTask>
              <bpmn:endEvent id="EndEvent_Boundary">
                <bpmn:incoming>Flow_4</bpmn:incoming>
              </bpmn:endEvent>
              <bpmn:sequenceFlow id="Flow_4" sourceRef="ServiceTask_Boundary" targetRef="EndEvent_Boundary" />
              """;

        return $$"""
                 <?xml version="1.0" encoding="UTF-8"?>
                 <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                   xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                                   xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                   id="Definitions_BoundaryTimer"
                                   targetNamespace="http://bpmn.io/schema/bpmn">
                   <bpmn:process id="Process_BoundaryTimer" isExecutable="true">
                     <bpmn:startEvent id="StartEvent_1">
                       <bpmn:outgoing>Flow_1</bpmn:outgoing>
                     </bpmn:startEvent>
                     <bpmn:serviceTask id="ServiceTask_1" name="Main worker">
                       <bpmn:extensionElements>
                         <zeebe:taskDefinition type="main-step" />
                       </bpmn:extensionElements>
                       <bpmn:incoming>Flow_1</bpmn:incoming>
                       <bpmn:outgoing>Flow_2</bpmn:outgoing>
                     </bpmn:serviceTask>
                     <bpmn:boundaryEvent id="BoundaryTimer_1"{{cancelActivityAttribute}} attachedToRef="ServiceTask_1">
                       <bpmn:outgoing>Flow_3</bpmn:outgoing>
                       <bpmn:timerEventDefinition id="TimerDefinition_1">
                         <bpmn:timeDuration xsi:type="bpmn:tFormalExpression">PT5S</bpmn:timeDuration>
                       </bpmn:timerEventDefinition>
                     </bpmn:boundaryEvent>
                     {{boundaryTargetDefinition}}
                     <bpmn:endEvent id="EndEvent_Main">
                       <bpmn:incoming>Flow_2</bpmn:incoming>
                     </bpmn:endEvent>
                     <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_1" targetRef="ServiceTask_1" />
                     <bpmn:sequenceFlow id="Flow_2" sourceRef="ServiceTask_1" targetRef="EndEvent_Main" />
                     <bpmn:sequenceFlow id="Flow_3" sourceRef="BoundaryTimer_1" targetRef="{{boundaryTarget}}" />
                   </bpmn:process>
                 </bpmn:definitions>
                 """;
    }

    private static string CreateRecurringTimerStartXml(string repetitionToken)
    {
        return $$"""
                 <?xml version="1.0" encoding="UTF-8"?>
                 <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL"
                                   xmlns:zeebe="http://camunda.org/schema/zeebe/1.0"
                                   xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"
                                   id="Definitions_RecurringTimerStart"
                                   targetNamespace="http://bpmn.io/schema/bpmn">
                   <bpmn:process id="Process_RecurringTimerStart" isExecutable="true">
                     <bpmn:startEvent id="StartEvent_Recurring">
                       <bpmn:outgoing>Flow_1</bpmn:outgoing>
                       <bpmn:timerEventDefinition id="TimerDefinition_1">
                         <bpmn:timeCycle xsi:type="bpmn:tFormalExpression">{{repetitionToken}}/PT2S</bpmn:timeCycle>
                       </bpmn:timerEventDefinition>
                     </bpmn:startEvent>
                     <bpmn:serviceTask id="ServiceTask_1" name="Wait for worker">
                       <bpmn:extensionElements>
                         <zeebe:taskDefinition type="recurring-timer-step" />
                       </bpmn:extensionElements>
                       <bpmn:incoming>Flow_1</bpmn:incoming>
                       <bpmn:outgoing>Flow_2</bpmn:outgoing>
                     </bpmn:serviceTask>
                     <bpmn:endEvent id="EndEvent_1">
                       <bpmn:incoming>Flow_2</bpmn:incoming>
                     </bpmn:endEvent>
                     <bpmn:sequenceFlow id="Flow_1" sourceRef="StartEvent_Recurring" targetRef="ServiceTask_1" />
                     <bpmn:sequenceFlow id="Flow_2" sourceRef="ServiceTask_1" targetRef="EndEvent_1" />
                   </bpmn:process>
                 </bpmn:definitions>
                 """;
    }
}

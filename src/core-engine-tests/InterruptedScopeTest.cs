using core_engine;
using FluentAssertions;
using Model;

namespace core_engine_tests;

public class InterruptedScopeTest
{
    // Testzweck: Unterbricht ein Ereignis einen Subprozess, verschwinden auch die darin
    // wartenden Aufgaben. Vorher blieben sie offen und hielten die Instanz fest.
    [TestCase("message")]
    [TestCase("signal")]
    [TestCase("timer")]
    public async System.Threading.Tasks.Task InterruptingBoundary_ShouldWithdrawEverythingInsideTheSubProcess(string kind)
    {
        var definition = kind switch
        {
            "message" => """<bpmn:messageEventDefinition messageRef="Msg" />""",
            "signal" => """<bpmn:signalEventDefinition signalRef="Sig" />""",
            _ => """<bpmn:timerEventDefinition><bpmn:timeDuration>PT1M</bpmn:timeDuration></bpmn:timerEventDefinition>"""
        };
        var instance = await Start($"""
            <bpmn:startEvent id="S"><bpmn:outgoing>F1</bpmn:outgoing></bpmn:startEvent>
            <bpmn:subProcess id="Sub"><bpmn:incoming>F1</bpmn:incoming><bpmn:outgoing>F2</bpmn:outgoing>
              <bpmn:startEvent id="SS"><bpmn:outgoing>I1</bpmn:outgoing></bpmn:startEvent>
              <bpmn:userTask id="Inner" name="Inner"><bpmn:incoming>I1</bpmn:incoming></bpmn:userTask>
              <bpmn:sequenceFlow id="I1" sourceRef="SS" targetRef="Inner" />
            </bpmn:subProcess>
            <bpmn:boundaryEvent id="B" attachedToRef="Sub"><bpmn:outgoing>F3</bpmn:outgoing>{definition}</bpmn:boundaryEvent>
            <bpmn:userTask id="After" name="After"><bpmn:incoming>F3</bpmn:incoming></bpmn:userTask>
            <bpmn:endEvent id="E"><bpmn:incoming>F2</bpmn:incoming></bpmn:endEvent>
            <bpmn:sequenceFlow id="F1" sourceRef="S" targetRef="Sub" />
            <bpmn:sequenceFlow id="F2" sourceRef="Sub" targetRef="E" />
            <bpmn:sequenceFlow id="F3" sourceRef="B" targetRef="After" />
            """);
        instance.GetActiveUserTasks().Select(token => token.CurrentBaseElement.Id).Should().Equal("Inner");

        switch (kind)
        {
            case "message": instance.HandleMessage(new Message { Name = "Abbruch" }); break;
            case "signal": instance.HandleSignal("Abbruch"); break;
            default: instance.HandleTime(DateTime.UtcNow.AddHours(1)); break;
        }

        var open = instance.GetActiveUserTasks().Should().ContainSingle().Subject;
        open.CurrentBaseElement.Id.Should().Be("After");
        instance.HandleTaskResult(open.Id, null);
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Sind nach einem Stillstand mehrere Timer eines ereignisbasierten Gateways
    // fällig, läuft genau ein Pfad weiter, und zwar der des frühesten Timers.
    [Test]
    public async System.Threading.Tasks.Task EventBasedGateway_ShouldFollowOnlyTheEarliestDueTimer()
    {
        var instance = await Start($"""
            <bpmn:startEvent id="S"><bpmn:outgoing>F1</bpmn:outgoing></bpmn:startEvent>
            <bpmn:eventBasedGateway id="G"><bpmn:incoming>F1</bpmn:incoming><bpmn:outgoing>F2</bpmn:outgoing><bpmn:outgoing>F3</bpmn:outgoing></bpmn:eventBasedGateway>
            {Timer("Late", "F2", "F4", "PT2M")}
            {Timer("Early", "F3", "F5", "PT1M")}
            <bpmn:userTask id="AfterLate" name="AfterLate"><bpmn:incoming>F4</bpmn:incoming></bpmn:userTask>
            <bpmn:userTask id="AfterEarly" name="AfterEarly"><bpmn:incoming>F5</bpmn:incoming></bpmn:userTask>
            <bpmn:sequenceFlow id="F1" sourceRef="S" targetRef="G" />
            <bpmn:sequenceFlow id="F2" sourceRef="G" targetRef="Late" />
            <bpmn:sequenceFlow id="F3" sourceRef="G" targetRef="Early" />
            <bpmn:sequenceFlow id="F4" sourceRef="Late" targetRef="AfterLate" />
            <bpmn:sequenceFlow id="F5" sourceRef="Early" targetRef="AfterEarly" />
            """);

        instance.HandleTime(DateTime.UtcNow.AddHours(1));

        instance.GetActiveUserTasks().Select(token => token.CurrentBaseElement.Id).Should().Equal("AfterEarly");
    }

    private static string Timer(string id, string incoming, string outgoing, string duration) => $"""
        <bpmn:intermediateCatchEvent id="{id}"><bpmn:incoming>{incoming}</bpmn:incoming><bpmn:outgoing>{outgoing}</bpmn:outgoing>
          <bpmn:timerEventDefinition><bpmn:timeDuration>{duration}</bpmn:timeDuration></bpmn:timerEventDefinition>
        </bpmn:intermediateCatchEvent>
        """;

    private static async System.Threading.Tasks.Task<InstanceEngine> Start(string elements)
    {
        var xml = $"""
            <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" id="Defs" targetNamespace="http://bpmn.io/schema/bpmn">
              <bpmn:message id="Msg" name="Abbruch" /><bpmn:signal id="Sig" name="Abbruch" />
              <bpmn:process id="P" isExecutable="true">{elements}</bpmn:process>
            </bpmn:definitions>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var model = await ModelParser.ParseModel(stream);
        return Helper.CreateProcessEngine(model.GetProcesses().First()).StartProcess(null);
    }
}

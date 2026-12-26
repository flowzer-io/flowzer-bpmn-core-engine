using System.Dynamic;
using BPMN.Activities;
using core_engine;
using core_engine.Exceptions;
using FluentAssertions;
using Flowzer.Shared;
using Model;

namespace core_engine_tests;

public class MultiInstanceTest
{
    private const string ServiceTask =
        """<bpmn:extensionElements><zeebe:taskDefinition type="pruefen" />{0}</bpmn:extensionElements>""";

    // Testzweck: Der Körper einer Mehrfachausführung ist kein eigener Auftrag und lässt sich
    // nicht direkt abschließen; der Prozess endet erst nach allen Durchläufen.
    [TestCase(false, 3)]
    [TestCase(true, 1)]
    public async System.Threading.Tasks.Task Body_ShouldNeverBeAJob(bool sequential, int expectedJobs)
    {
        var instance = await Start("serviceTask", string.Format(ServiceTask, ""), "[\"a\",\"b\",\"c\"]", sequential);
        var body = Body(instance);

        instance.GetActiveServiceTasks().Should().HaveCount(expectedJobs).And.NotContain(body);
        var completeBody = () => instance.HandleTaskResult(body.Id, new ExpandoObject());
        completeBody.Should().Throw<FlowzerRuntimeException>();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);

        for (var run = 0; run < 3; run++)
        {
            instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
            instance.HandleTaskResult(instance.GetActiveServiceTasks().First().Id, new ExpandoObject());
        }

        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Eine leere Liste hat keine Durchläufe; der Prozess läuft sofort weiter.
    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task EmptyCollection_ShouldCompleteImmediately(bool sequential)
    {
        var instance = await Start("serviceTask", string.Format(ServiceTask, ""), "[]", sequential);

        instance.GetActiveServiceTasks().Should().BeEmpty();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Eine Eingangszuordnung sieht in jedem Durchlauf dessen Element und weiterhin
    // die Variablen des Prozesses.
    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task InputMapping_ShouldSeeCurrentElementAndProcessVariables(bool sequential)
    {
        const string mapping = """<zeebe:ioMapping><zeebe:input source="=item" target="name" /><zeebe:input source="=liste" target="alle" /></zeebe:ioMapping>""";
        var instance = await Start("serviceTask", string.Format(ServiceTask, mapping), "[\"a\",\"b\",\"c\"]", sequential);

        var names = new List<object?>();
        while (instance.GetActiveServiceTasks().FirstOrDefault() is { } job && names.Count < 10)
        {
            names.Add(job.Variables.GetValue("name"));
            job.Variables.GetValue("alle").Should().NotBeNull();
            instance.HandleTaskResult(job.Id, new ExpandoObject());
        }

        names.Should().Equal("a", "b", "c");
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Ein mehrfach ausgeführter Unterprozess mit Eingangszuordnung gibt jedem
    // Durchlauf sein Element und die Variablen des Prozesses mit.
    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task SubProcessInputMapping_ShouldSeeCurrentElement(bool sequential)
    {
        var instance = await Start("subProcess", SubProcessContent("""<bpmn:extensionElements><zeebe:ioMapping><zeebe:input source="=item" target="name" /><zeebe:input source="=liste" target="alle" /></zeebe:ioMapping></bpmn:extensionElements>"""),
            "[\"a\",\"b\"]", sequential);

        var names = new List<object?>();
        while (instance.GetActiveUserTasks().FirstOrDefault() is { } task && names.Count < 10)
        {
            var run = instance.Tokens.Single(token => token.Id == task.ParentTokenId);
            names.Add(run.Variables.GetValue("name"));
            run.Variables.GetValue("alle").Should().NotBeNull();
            instance.HandleTaskResult(task.Id, new ExpandoObject());
        }

        names.Should().BeEquivalentTo(["a", "b"]);
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Endet eine Mehrfachausführung vorzeitig über ihre Bedingung, bleiben in den
    // übrigen Durchläufen eines Unterprozesses keine Aufgaben offen.
    [Test]
    public async System.Threading.Tasks.Task CompletionCondition_ShouldWithdrawOpenSubProcessRuns()
    {
        var instance = await Start("subProcess", SubProcessContent(""), "[\"a\",\"b\",\"c\"]", false,
            completion: "<bpmn:completionCondition>=true</bpmn:completionCondition>");
        instance.GetActiveUserTasks().Should().HaveCount(3);

        instance.HandleTaskResult(instance.GetActiveUserTasks().First().Id, new ExpandoObject());

        instance.GetActiveUserTasks().Should().BeEmpty();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Erfüllt erst das Ergebnis eines Durchlaufs die Abbruchbedingung, beginnt kein
    // weiterer Durchlauf und der Prozess läuft weiter, statt hängen zu bleiben.
    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task CompletionCondition_ShouldEndAfterTheResultThatMeetsIt(bool sequential)
    {
        var instance = await Start("serviceTask", string.Format(ServiceTask, ""), "[\"a\",\"b\",\"c\"]", sequential,
            completion: "<bpmn:completionCondition>=item = &#34;fertig&#34;</bpmn:completionCondition>");
        var result = new ExpandoObject();
        result.SetValue("item", "fertig");

        instance.HandleTaskResult(instance.GetActiveServiceTasks().First().Id, result);

        instance.GetActiveServiceTasks().Should().BeEmpty();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Meldet ein Durchlauf eine neue Ergebnisvariable, erkennt die Abbruchbedingung sie
    // ebenfalls. Die Ergebnisliste enthält nur die abgeschlossenen Durchläufe.
    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task CompletionCondition_ShouldSeeANewResultVariable(bool sequential)
    {
        var instance = await Start("serviceTask", string.Format(ServiceTask, ""), "[\"a\",\"b\",\"c\"]", sequential,
            completion: "<bpmn:completionCondition>=ok = true</bpmn:completionCondition>",
            loop: "outputCollection=\"ergebnisse\" outputElement=\"=ok\"");
        foreach (var ok in new[] { false, true })
        {
            instance.GetActiveServiceTasks().Should().NotBeEmpty();
            var result = new ExpandoObject();
            result.SetValue("ok", ok);
            instance.HandleTaskResult(instance.GetActiveServiceTasks().First().Id, result);
        }

        instance.GetActiveServiceTasks().Should().BeEmpty();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
        instance.MasterToken.Variables.GetValue("ergebnisse").Should().BeEquivalentTo(new[] { false, true });
    }

    // Testzweck: Eine Eingangszuordnung ersetzt die Variablen des Durchlaufs. Die Abbruchbedingung
    // darf sich trotzdem auf das Element und den Zähler beziehen.
    [TestCase("item = &#34;b&#34;", false)]
    [TestCase("item = &#34;b&#34;", true)]
    [TestCase("loopCounter = 2", false)]
    [TestCase("loopCounter = 2", true)]
    public async System.Threading.Tasks.Task CompletionCondition_ShouldSeeElementAndCounterDespiteInputMapping(
        string condition, bool sequential)
    {
        const string mapping = "<zeebe:ioMapping><zeebe:input source=\"=item\" target=\"name\" /></zeebe:ioMapping>";
        var instance = await Start("serviceTask", string.Format(ServiceTask, mapping), "[\"a\",\"b\",\"c\"]", sequential,
            completion: $"<bpmn:completionCondition>={condition}</bpmn:completionCondition>");

        foreach (var name in new[] { "a", "b" })
        {
            var task = instance.GetActiveServiceTasks().Single(t => Equals(t.Variables.GetValue("name"), name));
            instance.HandleTaskResult(task.Id, new ExpandoObject());
        }

        instance.GetActiveServiceTasks().Should().BeEmpty();
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Nur die innere Aufgabe läuft je Element, nicht der umgebende Teilprozess.
    [Test]
    public async System.Threading.Tasks.Task SubProcess_ShouldNotRepeatItsInnerLoop()
    {
        var content = SubProcessContent("").Replace("</bpmn:userTask>", """
            <bpmn:multiInstanceLoopCharacteristics>
              <bpmn:extensionElements><zeebe:loopCharacteristics inputCollection="=liste" inputElement="item" /></bpmn:extensionElements>
            </bpmn:multiInstanceLoopCharacteristics></bpmn:userTask>
            """);
        var instance = await Start("subProcess", content, "[1,2,3]", false, repeat: false);

        instance.GetActiveUserTasks().Should().HaveCount(3);
    }

    private static string SubProcessContent(string extension) => extension + """
        <bpmn:startEvent id="SS"><bpmn:outgoing>I1</bpmn:outgoing></bpmn:startEvent>
        <bpmn:userTask id="Inner" name="Inner"><bpmn:incoming>I1</bpmn:incoming><bpmn:outgoing>I2</bpmn:outgoing></bpmn:userTask>
        <bpmn:endEvent id="IE"><bpmn:incoming>I2</bpmn:incoming></bpmn:endEvent>
        <bpmn:sequenceFlow id="I1" sourceRef="SS" targetRef="Inner" /><bpmn:sequenceFlow id="I2" sourceRef="Inner" targetRef="IE" />
        """;

    // Testzweck: Eine Nachricht schließt genau einen Durchlauf eines Empfangs-Tasks ab,
    // nicht die ganze Mehrfachausführung.
    [Test]
    public async System.Threading.Tasks.Task Message_ShouldCompleteOneRunOnly()
    {
        var instance = await Start("receiveTask", "", "[\"a\",\"b\"]", false, "messageRef=\"Msg\"");

        instance.ActiveCatchMessages.Should().HaveCount(2);
        instance.HandleMessage(new Message { Name = "Antwort" });
        instance.ActiveCatchMessages.Should().HaveCount(1);
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Waiting);
        instance.HandleMessage(new Message { Name = "Antwort" });
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    // Testzweck: Ein angeheftetes Ereignis gilt der ganzen Mehrfachausführung. Es löst genau
    // einmal aus und zieht alle Durchläufe zurück, auch wenn der Fehler in einem davon entsteht.
    [TestCase("timer")]
    [TestCase("signal")]
    [TestCase("error")]
    public async System.Threading.Tasks.Task BoundaryEvent_ShouldInterruptAllRunsOnce(string kind)
    {
        var definition = kind switch
        {
            "timer" => "<bpmn:timerEventDefinition><bpmn:timeDuration>PT1M</bpmn:timeDuration></bpmn:timerEventDefinition>",
            "signal" => """<bpmn:signalEventDefinition signalRef="Sig" />""",
            _ => "<bpmn:errorEventDefinition />"
        };
        var instance = await Start("serviceTask", string.Format(ServiceTask, ""), "[\"a\",\"b\",\"c\"]", false,
            boundary: $"""
                <bpmn:boundaryEvent id="B" attachedToRef="T"><bpmn:outgoing>F3</bpmn:outgoing>{definition}</bpmn:boundaryEvent>
                <bpmn:userTask id="After" name="After"><bpmn:incoming>F3</bpmn:incoming></bpmn:userTask>
                <bpmn:sequenceFlow id="F3" sourceRef="B" targetRef="After" />
                """);

        switch (kind)
        {
            case "timer": instance.HandleTime(DateTime.UtcNow.AddHours(1)); break;
            case "signal": instance.HandleSignal("Abbruch"); break;
            default: instance.ThrowBpmnError(instance.GetActiveServiceTasks().First().Id, "KAPUTT"); break;
        }

        instance.GetActiveServiceTasks().Should().BeEmpty();
        instance.HandleTaskResult(instance.GetActiveUserTasks().Should().ContainSingle().Subject.Id, null);
        instance.ProcessInstanceState.Should().Be(ProcessInstanceState.Completed);
    }

    private static Token Body(InstanceEngine instance) => instance.Tokens.Single(token =>
        token.CurrentFlowNode is Activity { LoopCharacteristics: MultiInstanceLoopCharacteristics });

    private static async Task<InstanceEngine> Start(
        string element, string content, string list, bool sequential, string attributes = "",
        string boundary = "", string completion = "", string loop = "", bool repeat = true)
    {
        var repetition = repeat ? $"""
            <bpmn:multiInstanceLoopCharacteristics isSequential="{(sequential ? "true" : "false")}"><bpmn:extensionElements><zeebe:loopCharacteristics inputCollection="=liste" inputElement="item" {loop} /></bpmn:extensionElements>{completion}</bpmn:multiInstanceLoopCharacteristics>
            """ : "";
        var xml = $"""
            <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" xmlns:zeebe="http://camunda.org/schema/zeebe/1.0" id="Defs" targetNamespace="http://bpmn.io/schema/bpmn">
              <bpmn:message id="Msg" name="Antwort" /><bpmn:signal id="Sig" name="Abbruch" />
              <bpmn:process id="P" isExecutable="true">
                <bpmn:startEvent id="S"><bpmn:extensionElements><zeebe:ioMapping><zeebe:output source="={list.Replace("\"", "&#34;")}" target="liste" /></zeebe:ioMapping></bpmn:extensionElements><bpmn:outgoing>F1</bpmn:outgoing></bpmn:startEvent>
                <bpmn:{element} id="T" name="T" {attributes}>{content}<bpmn:incoming>F1</bpmn:incoming><bpmn:outgoing>F2</bpmn:outgoing>
                  {repetition}
                </bpmn:{element}>{boundary}
                <bpmn:endEvent id="E"><bpmn:incoming>F2</bpmn:incoming></bpmn:endEvent>
                <bpmn:sequenceFlow id="F1" sourceRef="S" targetRef="T" /><bpmn:sequenceFlow id="F2" sourceRef="T" targetRef="E" />
              </bpmn:process>
            </bpmn:definitions>
            """;
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var model = await ModelParser.ParseModel(stream);
        return Helper.CreateProcessEngine(model.GetProcesses().First()).StartProcess(null);
    }
}

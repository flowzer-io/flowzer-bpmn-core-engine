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

    private static Token Body(InstanceEngine instance) => instance.Tokens.Single(token =>
        token.CurrentFlowNode is Activity { LoopCharacteristics: MultiInstanceLoopCharacteristics });

    private static async Task<InstanceEngine> Start(
        string element, string content, string list, bool sequential, string attributes = "")
    {
        var xml = $"""
            <bpmn:definitions xmlns:bpmn="http://www.omg.org/spec/BPMN/20100524/MODEL" xmlns:zeebe="http://camunda.org/schema/zeebe/1.0" id="Defs" targetNamespace="http://bpmn.io/schema/bpmn">
              <bpmn:message id="Msg" name="Antwort" />
              <bpmn:process id="P" isExecutable="true">
                <bpmn:startEvent id="S"><bpmn:extensionElements><zeebe:ioMapping><zeebe:output source="={list.Replace("\"", "&#34;")}" target="liste" /></zeebe:ioMapping></bpmn:extensionElements><bpmn:outgoing>F1</bpmn:outgoing></bpmn:startEvent>
                <bpmn:{element} id="T" name="T" {attributes}>{content}<bpmn:incoming>F1</bpmn:incoming><bpmn:outgoing>F2</bpmn:outgoing>
                  <bpmn:multiInstanceLoopCharacteristics isSequential="{(sequential ? "true" : "false")}"><bpmn:extensionElements><zeebe:loopCharacteristics inputCollection="=liste" inputElement="item" /></bpmn:extensionElements></bpmn:multiInstanceLoopCharacteristics>
                </bpmn:{element}>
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

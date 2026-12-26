using System.Runtime.InteropServices;
using core_engine;
using core_engine.Expression;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using WebApiEngine.Background;
using WebApiEngine.BusinessLogic;

namespace WebApiEngine.Tests;

public class EngineStartupServiceTest
{
    // Testzweck: Der Start warnt beim Rückfall einmal mit Ursache und Folgen, ohne Fehlertext.
    [Test]
    public async Task StartingAsync_WhenV8IsMissing_ShouldWarnOnceAndContinue()
    {
        var config = FlowzerConfig.CreateDefault(() => throw new InvalidOperationException(
            "outer-detail", new DllNotFoundException("inner-detail")));

        var logger = await StartAsync(config);

        var warning = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Should().ContainSingle().Which;
        warning.Exception.Should().BeNull();
        warning.Message.Should().Contain(nameof(SimpleExpressionHandler))
            .And.Contain(nameof(DllNotFoundException)).And.Contain("ClearScript/V8")
            .And.Contain(RuntimeInformation.RuntimeIdentifier)
            .And.Contain("Bedingungen").And.Contain("Zuweisungen")
            .And.Contain("Entscheidungstabellen").And.Contain("nicht mit FEEL")
            .And.NotContain("outer-detail").And.NotContain("inner-detail");
    }

    // Testzweck: Mit aktivem FEEL gibt es beim Start keine Rückfallwarnung.
    [Test]
    public async Task StartingAsync_WithFeel_ShouldNotWarn()
    {
        DecisionFixtures.RequireFeelEngine();

        var logger = await StartAsync();

        logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    private static async Task<CapturingLogger<EngineStartupService>> StartAsync(FlowzerConfig? config = null)
    {
        var logger = new CapturingLogger<EngineStartupService>();
        var service = new EngineStartupService(new BpmnBusinessLogic(null!),
            Options.Create(new TimerSchedulerOptions { Enabled = false }), logger) { Config = config };
        await service.StartingAsync(CancellationToken.None);
        return logger;
    }
}

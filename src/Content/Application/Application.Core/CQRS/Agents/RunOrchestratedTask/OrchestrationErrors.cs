namespace Application.Core.CQRS.Agents.RunOrchestratedTask;

/// <summary>
/// Stable error codes for a failed orchestrated task, returned in <see cref="OrchestratedTaskResult.Error"/>
/// in place of model- or exception-authored text.
/// </summary>
/// <remarks>
/// A code rather than a message because the detail (a provider error, what the model returned) is
/// untrusted and can carry anything; it is logged, never returned.
/// </remarks>
public static class OrchestrationErrors
{
    /// <summary>The orchestrator could not be built, or its run failed before it produced a reply.</summary>
    public const string RunFailed = "orchestration.run_failed";
}

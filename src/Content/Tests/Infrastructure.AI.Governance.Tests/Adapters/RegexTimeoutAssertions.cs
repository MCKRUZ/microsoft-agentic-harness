using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.RegularExpressions;
using Domain.AI.Telemetry.Conventions;
using Xunit;

namespace Infrastructure.AI.Governance.Tests.Adapters;

/// <summary>
/// Shared body for the "every <c>[GeneratedRegex]</c> on this type carries a finite match timeout"
/// check, previously copy-pasted verbatim across five adapter test files (#580 /simplify finding —
/// the same reflection loop, differing only in the target <see cref="Type"/>).
/// </summary>
internal static class RegexTimeoutAssertions
{
    /// <summary>
    /// Security-review finding: several of this governance layer's sanitizers/scanners run over
    /// several MB of attacker-influenceable content. <c>[GeneratedRegex]</c>'s default
    /// <see cref="Regex.MatchTimeout"/> is <see cref="Regex.InfiniteMatchTimeout"/>, turning a
    /// pathological pattern into an unbounded hang rather than a bounded
    /// <see cref="RegexMatchTimeoutException"/>. Mutation test: remove <c>matchTimeoutMilliseconds</c>
    /// from any <c>[GeneratedRegex]</c> attribute on <paramref name="type"/> and this fails for that
    /// one pattern.
    /// </summary>
    public static void AssertAllHaveFiniteMatchTimeout(Type type)
    {
        foreach (var method in type
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.ReturnType == typeof(Regex) && m.GetParameters().Length == 0))
        {
            var regex = (Regex)method.Invoke(null, null)!;
            Assert.NotEqual(Regex.InfiniteMatchTimeout, regex.MatchTimeout);
        }
    }

    /// <summary>
    /// Runs <paramref name="act"/> and counts the sanitizer timeouts it reported under
    /// <paramref name="toolName"/>. A sanitizer catches its own regex timeouts and keeps going, so a
    /// pattern that lost its linear-time engine shows up here rather than as an exception. Pass a name
    /// no other test uses: the counter is shared by every test in the process.
    /// </summary>
    public static int CountTimeouts(string toolName, Action act)
    {
        var count = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == GovernanceConventions.SanitizerTimeouts)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == GovernanceConventions.ToolName && Equals(tag.Value, toolName))
                    Interlocked.Add(ref count, (int)value);
            }
        });
        listener.Start();

        act();
        return count;
    }
}

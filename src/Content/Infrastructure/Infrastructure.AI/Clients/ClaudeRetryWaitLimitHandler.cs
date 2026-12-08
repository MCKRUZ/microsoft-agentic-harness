using System.Globalization;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;

namespace Infrastructure.AI.Clients;

/// <summary>
/// Stops the Claude SDK from trying a call again when the server asks it to wait more than 60 seconds first. For
/// any other wait, makes the SDK use the one that was checked here.
/// </summary>
/// <remarks>
/// <para>
/// The SDK waits as long as it is asked to, up to about 24 days, and not every caller has a time limit. It obeys
/// <c>X-Should-Retry</c> before it looks at the status, even on a good reply. So when the wait is too long, this
/// sets that header to <c>false</c>, whatever the status. The SDK then uses the reply it has: an error stays the
/// server's own error, and a good reply is kept. Throwing here instead would lose the reply, and the SDK could
/// try again anyway.
/// </para>
/// <para>
/// When the wait is allowed, its headers are replaced with one number, because the SDK would read them again
/// later, with its own clock. A date could mean a much longer wait by then. If there is no usable wait, the
/// headers are only removed, and the SDK chooses its own short wait.
/// </para>
/// <para>
/// This reads every form the SDK does, because a form that only the SDK could read would be removed, and a long
/// wait would be missed. .NET's <see cref="HttpResponseHeaders.RetryAfter"/> reads fewer forms. The SDK ignores a
/// number too large for a <see cref="TimeSpan"/>, but this deliberately counts a huge or infinite number as too
/// long. The SDK uses only one value, but this uses the longest, so a short wait cannot hide a long one.
/// </para>
/// <para>
/// This limits only the wait the server asks for, not a call's total time or cost. The SDK's 10-minute limit on
/// each try may not cover reading the reply.
/// </para>
/// </remarks>
/// <param name="innerHandler">Sends the request.</param>
/// <param name="logger">Gets the warning that says why a call will not be tried again.</param>
internal sealed class ClaudeRetryWaitLimitHandler(HttpMessageHandler innerHandler, ILogger? logger)
    : DelegatingHandler(innerHandler)
{
    private const int MaxWaitSeconds = 60;
    private const string ShouldRetryHeader = "X-Should-Retry";
    private const string RetryAfterHeader = "Retry-After";
    private const string RetryAfterMsHeader = "Retry-After-Ms";

    // The SDK never waits longer than int.MaxValue milliseconds.
    private const double MaxLoggedWaitSeconds = int.MaxValue / 1000.0;

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        var waitSeconds = GetLongestWaitSeconds(response.Headers);
        if (waitSeconds > MaxWaitSeconds)
        {
            response.Headers.Remove(ShouldRetryHeader);
            response.Headers.Add(ShouldRetryHeader, "false");

            // The server controls the header text, so only the parsed number is logged. It must be finite, because
            // a log that writes JSON throws on infinity, and that would lose the reply. A longer wait is logged as
            // the cap, so the message says "at least".
            logger?.LogWarning(
                "This Claude call will not be tried again, because the server asked for a wait of at least " +
                "{RequestedWaitSeconds} seconds first. The longest wait allowed is {MaxWaitSeconds} seconds.",
                Math.Min(waitSeconds, MaxLoggedWaitSeconds), MaxWaitSeconds);
        }
        else
        {
            ReplaceWaitHeaders(response.Headers, waitSeconds);
        }

        return response;
    }

    /// <summary>
    /// Removes every wait header, so the SDK cannot read one again. Adds the checked wait back if it is more than
    /// zero, which NaN is not.
    /// </summary>
    private static void ReplaceWaitHeaders(HttpResponseHeaders headers, double waitSeconds)
    {
        headers.Remove(RetryAfterHeader);
        headers.Remove(RetryAfterMsHeader);

        if (waitSeconds > 0)
        {
            // Rounding up to a whole number avoids an exponent, and keeps a tiny wait above zero. The limit is
            // already a whole number of milliseconds, so this cannot go over it.
            var waitMilliseconds = (int)Math.Ceiling(waitSeconds * 1000);
            headers.Add(RetryAfterMsHeader, waitMilliseconds.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Returns the longest wait the headers ask for, or zero if none can be read. The result can be negative,
    /// infinite or NaN.
    /// </summary>
    private static double GetLongestWaitSeconds(HttpResponseHeaders headers)
    {
        var fromMilliseconds = GetValues(headers, RetryAfterMsHeader).Select(value => ParseNumber(value) / 1000);
        var fromSecondsOrDates =
            GetValues(headers, RetryAfterHeader).Select(value => ParseNumber(value) ?? ParseSecondsUntil(value));

        // Max ignores null, and ignores NaN if there is any other number, so neither can hide a long wait.
        return fromMilliseconds.Concat(fromSecondsOrDates).Max() ?? 0;
    }

    private static IEnumerable<string> GetValues(HttpResponseHeaders headers, string name) =>
        headers.TryGetValues(name, out var values) ? values : [];

    // Not a TimeSpan, which a huge number would overflow.
    private static double? ParseNumber(string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static double? ParseSecondsUntil(string value) =>
        DateTimeOffset.TryParse(
            value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? (date - DateTimeOffset.UtcNow).TotalSeconds
            : null;
}

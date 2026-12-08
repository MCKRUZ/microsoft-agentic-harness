using System.Net.Http.Json;
using Application.AI.Common.CQRS.Bundles.RunBundle;
using Domain.Common;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Presentation.ExecutionApi.Tests;

/// <summary>
/// Pins that starting a bundle run hands the caller's tenant to the run, not only the caller's id. A queued
/// run executes on a background worker after this request has ended, so whatever the controller leaves off
/// the command is unknown to the run: without the tenant it executes under the configured default tenant.
/// </summary>
public sealed class BundleRunCallerTenantTests
{
    [Fact]
    public async Task Run_AuthenticatedCallerWithATenant_PassesBothTheCallerAndTheTenantToTheRun()
    {
        var capture = new CapturingRunBundleHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services
                    .AddAuthentication(HeaderIdentityAuthenticationHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, HeaderIdentityAuthenticationHandler>(
                        HeaderIdentityAuthenticationHandler.SchemeName, _ => { });
                services.AddSingleton<IRequestHandler<RunBundleCommand, Result<RunBundleResult>>>(capture);
            }));
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/bundles/handle-1/runs")
        {
            Content = JsonContent.Create(new { userMessages = new[] { "hello" }, maxTurns = 1 })
        };
        request.Headers.Add(HeaderIdentityAuthenticationHandler.UserHeader, "user-a");
        request.Headers.Add(HeaderIdentityAuthenticationHandler.TenantHeader, "tenant-a");
        using var response = await client.SendAsync(request);

        capture.Received.Should().NotBeNull("the run command must reach its handler");
        capture.Received!.OwnerId.Should().Be("user-a");
        capture.Received.TenantId.Should().Be("tenant-a");
    }

    /// <summary>Stands in for the real handler: records the command and refuses it, so nothing is staged or run.</summary>
    private sealed class CapturingRunBundleHandler : IRequestHandler<RunBundleCommand, Result<RunBundleResult>>
    {
        public RunBundleCommand? Received { get; private set; }

        public Task<Result<RunBundleResult>> Handle(RunBundleCommand request, CancellationToken cancellationToken)
        {
            Received = request;
            return Task.FromResult(Result<RunBundleResult>.NotFound("Captured by the test; not run."));
        }
    }
}

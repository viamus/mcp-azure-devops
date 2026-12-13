using System.Text.Json;
using Moq;
using Viamus.Azure.Devops.Mcp.Server.Models;
using Viamus.Azure.Devops.Mcp.Server.Services;
using Viamus.Azure.Devops.Mcp.Server.Tools;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Tools;

public sealed class PullRequestPolicyOverrideToolsTests
{
    private readonly Mock<IAzureDevOpsService> _service = new(MockBehavior.Strict);

    [Theory]
    [InlineData("Completed", true)]
    [InlineData("Active", false)]
    public async Task Complete_UsesScopedExplicitOptions_AndReportsActualPullRequestState(string status, bool completed)
    {
        var accessor = new AzureDevOpsOrganizationContextAccessor();
        var tools = new PullRequestTools(_service.Object, accessor);
        using var originalScope = accessor.Use("original");
        using var cancellation = new CancellationTokenSource();
        _service.Setup(service => service.CompletePullRequestWithPolicyOverrideAsync(
                "repo", 123, "Urgent rollback", "Squash", false, "project", cancellation.Token))
            .Callback(() => Assert.Equal("secondary", accessor.CurrentOrganization))
            .ReturnsAsync(new PullRequestDto { PullRequestId = 123, Status = status });

        var result = await tools.CompletePullRequestWithPolicyOverride(
            "repo", 123, "  Urgent rollback  ", " sQuAsH ", false, "project", "secondary", cancellation.Token);

        using var json = JsonDocument.Parse(result);
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(completed, json.RootElement.GetProperty("completed").GetBoolean());
        Assert.Equal(status, json.RootElement.GetProperty("pullRequest").GetProperty("status").GetString());
        Assert.Equal("original", accessor.CurrentOrganization);
        _service.VerifyAll();
    }

    [Theory]
    [InlineData(" ", 123, "Urgent rollback", null, "Repository name or ID is required")]
    [InlineData("repo", 0, "Urgent rollback", null, "Pull request ID must be a positive integer")]
    [InlineData("repo", 123, "", null, "reason")]
    [InlineData("repo", 123, " \t", null, "reason")]
    [InlineData("repo", 123, "Urgent rollback", "1", "Unsupported merge strategy")]
    public async Task InvalidArguments_ReturnErrorWithoutCallingService(
        string repository, int id, string reason, string? strategy, string error)
    {
        var result = await new PullRequestTools(_service.Object).CompletePullRequestWithPolicyOverride(
            repository, id, reason, strategy);

        using var json = JsonDocument.Parse(result);
        Assert.Contains(error, json.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        _service.VerifyNoOtherCalls();
    }
}

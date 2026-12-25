using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Moq;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;
using Viamus.Azure.Devops.Mcp.Server.Tools;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Services;

public sealed class WorkItemIdentityTests
{
    [Fact]
    public async Task GetWorkItemReturnsTheCurrentRevisionTeamProjectAndTags()
    {
        const string url = "https://dev.azure.com/example";
        var options = Options.Create(new AzureDevOpsOptions { OrganizationUrl = url, PersonalAccessToken = "test-only" });
        using var service = new AzureDevOpsService(options, NullLogger<AzureDevOpsService>.Instance,
            new AzureDevOpsOrganizationContextAccessor());
        var sdk = new Mock<WorkItemTrackingHttpClient>(MockBehavior.Strict, new Uri(url),
            (VssCredentials)new VssBasicCredential("", "test-only"));
        AzureDevOpsServiceTestClients.RegisterClient(service, sdk.Object);
        var item = new WorkItem
        {
            Id = 42,
            Rev = 7,
            Fields = new Dictionary<string, object>
            {
                ["System.TeamProject"] = "Project",
                ["System.Tags"] = "One; Two"
            }
        };
        sdk.Setup(c => c.GetWorkItemAsync("Project", 42, null, null, WorkItemExpand.All, null, default))
            .ReturnsAsync(item);

        using var result = JsonDocument.Parse(await new WorkItemTools(service).GetWorkItem(42, "Project"));
        var body = result.RootElement;
        Assert.Equal(7, body.GetProperty("revision").GetInt32());
        Assert.Equal("Project", body.GetProperty("teamProject").GetString());
        Assert.Equal("One; Two", body.GetProperty("tags").GetString());
        sdk.VerifyAll();
        sdk.VerifyNoOtherCalls();
    }
}

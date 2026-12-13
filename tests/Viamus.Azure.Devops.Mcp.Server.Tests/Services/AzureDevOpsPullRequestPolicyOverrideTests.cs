using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;
using static Viamus.Azure.Devops.Mcp.Server.Tests.Services.AzureDevOpsServiceTestClients;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Services;

public sealed class AzureDevOpsPullRequestPolicyOverrideTests
{
    private const string SourceCommit = "0123456789abcdef0123456789abcdef01234567";
    private static readonly Uri OrganizationUrl = new("https://secondary.localhost:1");

    [Theory]
    [InlineData(null, false, null, null, GitPullRequestMergeStrategy.NoFastForward, false)]
    [InlineData(null, true, null, null, GitPullRequestMergeStrategy.Squash, false)]
    [InlineData(GitPullRequestMergeStrategy.RebaseMerge, true, null, null, GitPullRequestMergeStrategy.RebaseMerge, false)]
    [InlineData(GitPullRequestMergeStrategy.RebaseMerge, false, " squash ", true, GitPullRequestMergeStrategy.Squash, true)]
    public async Task Complete_SendsOneScopedPatchWithCurrentSourceCommitAndPolicyOverride(
        GitPullRequestMergeStrategy? existingStrategy, bool legacySquash, string? strategy, bool? deleteSourceBranch,
        GitPullRequestMergeStrategy expectedStrategy, bool expectedDeleteSourceBranch)
    {
        var accessor = new AzureDevOpsOrganizationContextAccessor();
        using var service = CreateService(accessor);
        using var organization = accessor.Use("secondary");
        var serializer = new VssJsonMediaTypeFormatter(true).SerializerSettings;
        var current = new GitPullRequest
        {
            PullRequestId = 123,
            Status = PullRequestStatus.Active,
            IsDraft = false,
            Title = "Urgent rollback",
            LastMergeSourceCommit = new GitCommitRef { CommitId = SourceCommit, Comment = "Do not forward the commit message" },
            CompletionOptions = new GitPullRequestCompletionOptions
            {
                MergeStrategy = existingStrategy,
                SquashMerge = legacySquash,
                DeleteSourceBranch = true,
                BypassReason = "Old reason"
            }
        };
        using var handler = new RecordingGitHandler(async (request, cancellationToken) =>
        {
            Assert.Equal(OrganizationUrl.Host, request.RequestUri!.Host);
            Assert.Equal("/secondary-project/_apis/git/repositories/repo/pullRequests/123", request.RequestUri.AbsolutePath,
                ignoreCase: true);

            if (request.Method == HttpMethod.Get)
                return AzureDevOpsResponse(request, current);

            Assert.Equal(HttpMethod.Patch, request.Method);
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var payload = JObject.Parse(body);
            Assert.Equal("completed", payload["status"]!.Value<string>(), ignoreCase: true);
            var source = Assert.IsType<JObject>(payload["lastMergeSourceCommit"]);
            Assert.Equal(SourceCommit, source["commitId"]!.Value<string>());
            Assert.Single(source.Properties());
            var options = Assert.IsType<JObject>(payload["completionOptions"]);
            Assert.True(options["bypassPolicy"]!.Value<bool>());
            Assert.Equal("Urgent rollback approved by incident lead", options["bypassReason"]!.Value<string>());
            Assert.Null(payload["autoCompleteSetBy"]);
            Assert.Null(payload["reviewers"]);
            Assert.Null(payload["title"]);
            Assert.Null(payload["targetRefName"]);
            Assert.Null(payload["isDraft"]);

            var update = JsonConvert.DeserializeObject<GitPullRequest>(body, serializer)!;
            Assert.Equal(expectedStrategy, update.CompletionOptions.MergeStrategy);
            Assert.Equal(expectedDeleteSourceBranch, update.CompletionOptions.DeleteSourceBranch);
            return AzureDevOpsResponse(request, new GitPullRequest
            {
                PullRequestId = 123,
                Status = PullRequestStatus.Completed,
                LastMergeSourceCommit = update.LastMergeSourceCommit,
                CompletionOptions = update.CompletionOptions
            });
        });
        var git = new GitHttpClient(OrganizationUrl, handler, disposeHandler: false);
        var locations = new ApiResourceLocationCollection();
        locations.AddResourceLocation(new ApiResourceLocation
        {
            Id = Guid.Parse("9946fd70-0d40-406e-b686-b4744cbbcc37"),
            Area = "git",
            ResourceName = "pullRequests",
            RouteTemplate = "{project}/_apis/{area}/repositories/{repositoryId}/{resource}/{pullRequestId}",
            MinVersion = new Version(1, 0),
            MaxVersion = new Version(7, 2),
            ReleasedVersion = new Version(7, 1),
            ResourceVersion = 1
        });
        git.SetResourceLocations(locations);
        RegisterClient(service, git);

        var result = await service.CompletePullRequestWithPolicyOverrideAsync(
            "repo", 123, "  Urgent rollback approved by incident lead  ", strategy, deleteSourceBranch);

        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Patch }, handler.Methods);
        Assert.Equal("Completed", result.Status);
        Assert.Equal(SourceCommit, result.LastMergeSourceCommitId);
    }

    [Theory]
    [InlineData(PullRequestStatus.Completed, false, SourceCommit, "active, non-draft")]
    [InlineData(PullRequestStatus.Abandoned, false, SourceCommit, "active, non-draft")]
    [InlineData(PullRequestStatus.Active, true, SourceCommit, "active, non-draft")]
    [InlineData(PullRequestStatus.Active, false, null, "no source commit")]
    public async Task IneligiblePullRequest_SendsNoUpdate(PullRequestStatus status, bool isDraft, string? sourceCommit, string error)
    {
        var accessor = new AzureDevOpsOrganizationContextAccessor();
        using var service = CreateService(accessor);
        using var cancellation = new CancellationTokenSource();
        var git = new Mock<GitHttpClient>(MockBehavior.Strict, OrganizationUrl, (VssCredentials)new VssBasicCredential("", "fake"));
        git.Setup(client => client.GetPullRequestAsync(
                "project", "repo", 123, null, null, null, null, null, null, cancellation.Token))
            .ReturnsAsync(new GitPullRequest
            {
                Status = status,
                IsDraft = isDraft,
                LastMergeSourceCommit = sourceCommit is null ? null : new GitCommitRef { CommitId = sourceCommit }
            });
        RegisterClient(service, git.Object);

        var failure = await Assert.ThrowsAsync<ArgumentException>(() => service.CompletePullRequestWithPolicyOverrideAsync(
            "repo", 123, "Urgent rollback", project: "project", cancellationToken: cancellation.Token));

        Assert.Contains(error, failure.Message, StringComparison.OrdinalIgnoreCase);
        git.VerifyAll();
        git.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("", 123, "Urgent rollback", null)]
    [InlineData("repo", 0, "Urgent rollback", null)]
    [InlineData("repo", 123, " \t", null)]
    [InlineData("repo", 123, "Urgent rollback", "1")]
    public async Task InvalidArguments_AreRejectedBeforeConnecting(string repository, int id, string reason, string? strategy)
    {
        var accessor = new AzureDevOpsOrganizationContextAccessor();
        using var service = CreateService(accessor);
        using var organization = accessor.Use("unconfigured");

        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            service.CompletePullRequestWithPolicyOverrideAsync(repository, id, reason, strategy));
    }

    private static HttpResponseMessage AzureDevOpsResponse(HttpRequestMessage request, GitPullRequest result)
    {
        var serializer = new VssJsonMediaTypeFormatter(true).SerializerSettings;
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new StringContent(JsonConvert.SerializeObject(result, serializer), Encoding.UTF8, "application/json")
        };
    }

    private static AzureDevOpsService CreateService(AzureDevOpsOrganizationContextAccessor accessor) => new(
        Options.Create(new AzureDevOpsOptions
        {
            Organizations =
            [
                new() { Name = "primary", OrganizationUrl = "https://primary.localhost:1", PersonalAccessToken = "fake" },
                new() { Name = "secondary", OrganizationUrl = OrganizationUrl.ToString(), PersonalAccessToken = "fake", DefaultProject = "secondary-project" }
            ]
        }), NullLogger<AzureDevOpsService>.Instance, accessor);

    private sealed class RecordingGitHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            return send(request, cancellationToken);
        }
    }
}

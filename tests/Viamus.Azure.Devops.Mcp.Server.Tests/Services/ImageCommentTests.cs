using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi;
using Microsoft.TeamFoundation.WorkItemTracking.WebApi.Models;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi.Patch.Json;
using Moq;
using Viamus.Azure.Devops.Mcp.Core.Errors;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Services;

public sealed class ImageCommentTests
{
    [Theory]
    [InlineData("html", "success")]
    [InlineData("markdown", "success")]
    [InlineData("html", "wrong-project")]
    [InlineData("html", "lost-response")]
    public async Task VerifyUploadLinkAndComment(string format, string scenario)
    {
        const string url = "https://dev.azure.com/example";
        const string attachmentUrl = url + "/_apis/wit/attachments/proof";
        var attachmentId = Guid.NewGuid();
        var options = Options.Create(new AzureDevOpsOptions { OrganizationUrl = url, PersonalAccessToken = "test-only" });
        using var service = new AzureDevOpsService(options, NullLogger<AzureDevOpsService>.Instance,
            new AzureDevOpsOrganizationContextAccessor());
        var sdk = new Mock<WorkItemTrackingHttpClient>(MockBehavior.Strict, new Uri(url),
            (VssCredentials)new VssBasicCredential("", "test-only"));
        AzureDevOpsServiceTestClients.RegisterClient(service, sdk.Object);

        var item = new WorkItem
        {
            Id = 42,
            Fields = new Dictionary<string, object> { ["System.TeamProject"] = scenario == "wrong-project" ? "Other" : "Project" }
        };
        sdk.Setup(c => c.GetWorkItemAsync("Project", 42, It.IsAny<IEnumerable<string>>(), null, null, null, default))
            .ReturnsAsync(item);
        if (scenario != "wrong-project")
        {
            sdk.Setup(c => c.CreateAttachmentAsync(It.IsAny<Stream>(), "Project", "proof.png", null, null, null, default))
                .ReturnsAsync(new AttachmentReference { Id = attachmentId, Url = attachmentUrl });
            sdk.Setup(c => c.UpdateWorkItemAsync(It.Is<JsonPatchDocument>(patch =>
                    patch.Count == 1 && patch[0].Path == "/relations/-" &&
                    System.Text.Json.JsonSerializer.Serialize(patch[0].Value, (System.Text.Json.JsonSerializerOptions?)null).Contains("AttachedFile")),
                    "Project", 42, null, null, null, null, null, default))
                .ReturnsAsync(item);
            var commentFormat = format == "html" ? CommentFormat.Html : CommentFormat.Markdown;
            var body = format == "html"
                ? $"Check<p><img src=\"{attachmentUrl}\" alt=\"[a]&amp;b\" /></p>"
                : $"Check\n\n![\\[a\\]&b]({attachmentUrl})";
            var post = sdk.Setup(c => c.AddWorkItemCommentAsync(It.Is<CommentCreate>(request => request.Text == body),
                "Project", 42, commentFormat, null, default));
            if (scenario == "lost-response")
                post.ThrowsAsync(new HttpRequestException("private", null, System.Net.HttpStatusCode.BadGateway));
            else
                post.ReturnsAsync(new Comment { Id = 12, Text = body, WorkItemId = 42 });
        }

        var call = service.AddWorkItemCommentWithImageAsync(42, "Check", "proof.png", [1, 2, 3], "[a]&b", format, "Project");
        if (scenario == "wrong-project")
            await Assert.ThrowsAsync<ArgumentException>(() => call);
        else if (scenario == "lost-response")
        {
            var error = AzureDevOpsErrorClassifier.Classify(await Assert.ThrowsAsync<ImageCommentWriteException>(() => call));
            Assert.False(error.Retryable);
            Assert.Equal("IMAGE_COMMENT_UNCONFIRMED", error.ErrorCode);
            Assert.Equal(502, error.HttpStatusCode);
            Assert.Contains(attachmentId.ToString(), error.Error);
            Assert.DoesNotContain("private", error.Error);
        }
        else
        {
            var result = await call;
            Assert.Equal(attachmentId, result.Attachment.Id);
            Assert.Equal(12, result.Comment.Id);
        }
        sdk.VerifyAll();
        sdk.VerifyNoOtherCalls();
        Assert.Equal(scenario == "wrong-project" ? 1 : 4, sdk.Invocations.Count);
    }
}

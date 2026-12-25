using System.Text.Json;
using Viamus.Azure.Devops.Mcp.Server.Models;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Models;

public class WorkItemCommentWithImageDtoTests
{
    [Fact]
    public void WorkItemCommentWithImageDto_ShouldSerializeNestedAttachmentAndComment()
    {
        var dto = new WorkItemCommentWithImageDto
        {
            WorkItemId = 123,
            Format = "Markdown",
            Attachment = new WorkItemAttachmentDto
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                Name = "proof.png",
                Size = 128,
                Url = "https://dev.azure.com/example/_apis/wit/attachments/11111111-1111-1111-1111-111111111111"
            },
            Comment = new WorkItemCommentDto
            {
                Id = 42,
                WorkItemId = 123,
                Text = "Validation evidence\n\n![proof](attachment-url)",
                Format = "Markdown"
            }
        };

        var json = JsonSerializer.Serialize(dto);

        Assert.Contains("\"WorkItemId\":123", json);
        Assert.Contains("\"Format\":\"Markdown\"", json);
        Assert.Contains("\"Name\":\"proof.png\"", json);
        Assert.Contains("\"Id\":42", json);
    }
}

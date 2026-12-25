namespace Viamus.Azure.Devops.Mcp.Server.Models;

/// <summary>
/// Result of uploading an image, linking it to a work item, and embedding it in a comment.
/// </summary>
public sealed record WorkItemCommentWithImageDto
{
    public int WorkItemId { get; init; }
    public required string Format { get; init; }
    public required WorkItemAttachmentDto Attachment { get; init; }
    public required WorkItemCommentDto Comment { get; init; }
}

namespace Viamus.Azure.Devops.Mcp.Core.Errors;

/// <summary>Capture only confirmed progress in a multi-step Azure write. Do not replay it automatically.</summary>
public sealed class ImageCommentWriteException(int workItemId, Guid? attachmentId, bool linked, Exception cause)
    : Exception(attachmentId is null
        ? $"Image upload for work item {workItemId} was not confirmed."
        : linked
            ? $"Attachment {attachmentId} is linked to work item {workItemId}. Comment creation was not confirmed."
            : $"Attachment {attachmentId} was uploaded. Linking it to work item {workItemId} was not confirmed.", cause);

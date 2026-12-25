using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Viamus.Azure.Devops.Mcp.Server.Services;

namespace Viamus.Azure.Devops.Mcp.Server.Tools;

/// <summary>Stable wire values that clients can discover from the MCP input schema.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<WorkflowAction>))]
public enum WorkflowAction
{
    item, areas, board, typeField, field, update, comments, comment,
    previewAssign, assign, previewMove, move, postComment
}

/// <summary>Constrained operations for the desktop host. The MCP owns the Azure credential.</summary>
[McpServerToolType]
public sealed class WorkflowBoardTools(WorkflowBoardClient client)
{
    [McpServerTool(Name = "workflow_board_request")]
    [Description("Workflow Host board operations. Read item, areas, board, typeField, field, update, comments or comment. " +
        "Use previewAssign before assign to validate an executor email in System.AssignedTo at a revision. " +
        "Use previewMove to validate transitions. Only assign, move and postComment write and require authorization. " +
        "Both move operations need a revision and the next Experiment state. Closing from Validation requires " +
        "ObservedResult, ExperimentEvidence and separate Yes/No values for Success and Proceed in fieldsJson. " +
        "Returns status and body. Never replay an uncertain write.")]
    public Task<string> WorkflowBoardRequest(
        [Description("Exact organization name in the dev.azure.com URL")] string organization,
        string project,
        string team,
        int workItemId,
        WorkflowAction operation,
        string board = "Delivery Flow",
        [Description("Experiment field reference name")] string? field = null,
        int? revision = null,
        int? commentId = null,
        string? state = null,
        [Description("JSON object of one System.AssignedTo email for assignment or validated Experiment fields for moves")] string? fieldsJson = null,
        [Description("Shared formatted comment containing its WF marker and PNG")] string? html = null,
        CancellationToken cancellationToken = default) =>
        client.ExecuteAsync(new(organization, project, team, workItemId, operation.ToString(), board, field, revision,
            commentId, state, fieldsJson, html), cancellationToken);
}

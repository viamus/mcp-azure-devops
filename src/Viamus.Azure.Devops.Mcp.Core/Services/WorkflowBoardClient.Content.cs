using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Viamus.Azure.Devops.Mcp.Server.Services;

public sealed partial class WorkflowBoardClient
{
    private const string DescriptionField = "System.Description";

    private static bool ValidContentRequest(WorkflowBoardOperation input, out string? description)
    {
        description = null;
        if (input.Board is null || input.State is not null || input.CommentId is not null
            || input.Field is not null || input.Html is not null || input.Revision is <= 0)
            return false;
        if (input.Operation == "content")
            return input.FieldsJson is null;
        if (input.Revision is null || input.FieldsJson is not { Length: > 0 and <= 1048576 })
            return false;

        using var document = JsonDocument.Parse(input.FieldsJson);
        var fields = document.RootElement;
        if (fields.ValueKind != JsonValueKind.Object || fields.EnumerateObject().Count() != 1
            || !fields.TryGetProperty(DescriptionField, out var value) || value.ValueKind != JsonValueKind.String)
            return false;
        description = value.GetString();
        return !string.IsNullOrWhiteSpace(description) && !description.Contains('\0');
    }

    // Never follow a relation URL. Extract only its positive numeric ID and resolve
    // the parent through the same configured organization and project as the child.
    private static int? ParentId(JsonObject snapshot, JsonObject fields)
    {
        int? parent = fields["System.Parent"]?.GetValue<int>();
        var found = false;
        if (snapshot["relations"] is JsonArray relations)
        {
            foreach (var relation in relations)
            {
                if (relation?["rel"]?.GetValue<string>() != "System.LinkTypes.Hierarchy-Reverse")
                    continue;

                if (found || !Uri.TryCreate(relation["url"]?.GetValue<string>(), UriKind.Absolute, out var link)
                    || link.Scheme != Uri.UriSchemeHttps || link.Segments.Length < 4
                    || !link.Segments[^4].Equals("_apis/", StringComparison.OrdinalIgnoreCase)
                    || !link.Segments[^3].Equals("wit/", StringComparison.OrdinalIgnoreCase)
                    || !link.Segments[^2].Equals("workItems/", StringComparison.OrdinalIgnoreCase)
                    || !int.TryParse(link.Segments[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                    || parent.HasValue && parent != id)
                    return null;
                parent = id;
                found = true;
            }
        }
        return parent is > 0 ? parent : null;
    }

    private async Task<string> ContentAsync(WorkflowBoardOperation input, string wit, string team, JsonObject snapshot,
        JsonObject settings, string? description, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var fields = snapshot["fields"]!.AsObject();
        var parentId = ParentId(snapshot, fields);
        if (!parentId.HasValue || parentId == input.WorkItemId)
            return Error(409, "parent_not_confirmed");

        var (status, parent) = await ReadAsync($"{wit}/workitems/{parentId}{Version}", auth, ct);
        if (status != 200)
            return Error(status, "parent_unavailable");
        if (parent["id"]?.GetValue<int>() != parentId || parent["fields"] is not JsonObject parentFields
            || !string.Equals(parentFields["System.TeamProject"]?.GetValue<string>(), input.Project, StringComparison.OrdinalIgnoreCase))
            return Error(403, "wrong_project");
        if (!TeamIncludes(settings, parentFields["System.AreaPath"]?.GetValue<string>()))
            return Error(403, "outside_team");

        // The parent and child may be on different boards. Only the parent must
        // be mapped on the requested board, and both items must be in the team.
        var (boardStatus, board) = await ReadAsync(BoardUrl(team, input.Board!), auth, ct);
        if (boardStatus != 200)
            return Error(boardStatus, "board_unavailable");
        if (board["name"]?.GetValue<string>() != input.Board || board["columns"] is not JsonArray columns
            || parentFields["System.WorkItemType"]?.GetValue<string>() is not { Length: > 0 } kind
            || parentFields["System.State"]?.GetValue<string>() is not { Length: > 0 } state
            || !columns.Any(column => column?["stateMappings"]?[kind]?.GetValue<string>() == state))
            return Error(403, "outside_board");

        if (snapshot["rev"]?.GetValue<int>() is not > 0
            || fields[DescriptionField] is { } original && original.GetValueKind() != JsonValueKind.String
            || fields["Microsoft.VSTS.Common.AcceptanceCriteria"] is { } criteria && criteria.GetValueKind() != JsonValueKind.String
            || string.IsNullOrWhiteSpace(fields["System.Title"]?.GetValue<string>())
            || string.IsNullOrWhiteSpace(fields["System.State"]?.GetValue<string>())
            || string.IsNullOrWhiteSpace(fields["System.WorkItemType"]?.GetValue<string>()))
            return Error(502, "unconfirmed_response");
        if (input.Operation == "content")
        {
            fields["System.Parent"] = parentId.Value;
            fields[DescriptionField] ??= "";
            fields["Microsoft.VSTS.Common.AcceptanceCriteria"] ??= "";
            var body = WorkflowBoardResponse.Select("content", snapshot);
            return JsonSerializer.Serialize(new { status = 200, body });
        }

        var patch = new object[]
        {
            new { op = "test", path = "/rev", value = input.Revision },
            new { op = fields[DescriptionField] is null ? "add" : "replace", path = "/fields/" + DescriptionField, value = description }
        };
        var url = $"{wit}/workitems/{input.WorkItemId}{Version}" + (input.Operation == "previewContent" ? "&validateOnly=true" : "");
        using var request = new HttpRequestMessage(HttpMethod.Patch, url)
        {
            Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json")
        };
        var (writeStatus, receipt) = await SendAsync(request, auth, ct);
        if (writeStatus is 200 or 201 && (receipt["id"]?.GetValue<int>() != input.WorkItemId
            || receipt["rev"]?.GetValue<int>() is not int revision
            || (revision != input.Revision + 1L && !(input.Operation == "previewContent" && revision == input.Revision))))
            return Error(502, "unconfirmed_response");
        var result = writeStatus is 200 or 201 ? WorkflowBoardResponse.Select(input.Operation, receipt)
            : writeStatus == 400 ? WorkflowBoardResponse.Validation(receipt) : new JsonObject();
        return JsonSerializer.Serialize(new { status = writeStatus, body = result });
    }
}

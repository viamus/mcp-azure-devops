using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Viamus.Azure.Devops.Mcp.Server.Configuration;

namespace Viamus.Azure.Devops.Mcp.Server.Services;

public sealed record WorkflowBoardOperation(
    string Organization, string Project, string Team, int WorkItemId, string Operation,
    string? Board = null, string? Field = null, int? Revision = null, int? CommentId = null,
    string? State = null, string? FieldsJson = null, string? Html = null);

/// <summary>
/// Each route is constructed here from validated segments. The caller cannot supply a URL,
/// HTTP headers, JSON Patch operations, rule overrides or credentials.
/// </summary>
public sealed partial class WorkflowBoardClient(HttpClient http, IOptions<AzureDevOpsOptions> options)
{
    private const string CommentsVersion = "?api-version=7.1-preview.4";
    private const string Version = "?api-version=7.1";

    public async Task<string> ExecuteAsync(WorkflowBoardOperation input, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(input.Organization ?? "", @"\A[A-Za-z0-9-]{1,50}\z")
            || !Segment(input.Project) || !Segment(input.Team) || (input.Board is not null && !Segment(input.Board)) || input.WorkItemId <= 0)
            return Error(400, "invalid_target");

        var root = $"https://dev.azure.com/{input.Organization}";
        var matches = options.Value.GetConfiguredOrganizations()
            .Where(o => string.Equals(o.OrganizationUrl?.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1 || string.IsNullOrWhiteSpace(matches[0].PersonalAccessToken))
            return Error(403, "organization_not_configured");

        var project = $"{root}/{Uri.EscapeDataString(input.Project)}";
        var team = $"{project}/{Uri.EscapeDataString(input.Team)}/_apis/work";
        var wit = $"{project}/_apis/wit";
        var item = $"{wit}/workitems/{input.WorkItemId}";
        var auth = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($":{matches[0].PersonalAccessToken}")));

        // Include the authorization reads in the call deadline. Do not retry uncertain writes.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(12));
        cancellationToken = deadline.Token;

        var contentRequest = input.Operation is "content" or "previewContent" or "updateContent";
        var typeField = input.Operation == "typeField";
        var childRequest = input.Operation is "previewCreate" or "creationField";
        string? childType = null;
        string? description = null;
        Dictionary<string, string>? additional;
        HttpRequestMessage? pending;
        try
        {
            additional = input.Operation is "previewMove" or "move" ? MovementFields(input) : null;
            if (contentRequest)
            {
                if (!ValidContentRequest(input, out description))
                    return Error(400, "invalid_operation");
                pending = null;
            }
            else if (childRequest)
            {
                if (input.FieldsJson is not { Length: > 0 and <= 262144 }
                    || JsonNode.Parse(input.FieldsJson) is not JsonObject parameters
                    || parameters["workItemType"] is not JsonValue typeValue
                    || !typeValue.TryGetValue<string>(out childType) || !Segment(childType))
                    return Error(400, "invalid_operation");

                if (input.Operation == "previewCreate")
                {
                    if (parameters.Count != 2 || parameters["fields"] is not JsonObject requested
                        || input.Revision is not > 0 || !ValidChildFields(requested))
                        return Error(400, "invalid_operation");
                    pending = PreviewChild(wit, item, childType, requested);
                }
                else
                {
                    if (parameters.Count != 1 || !Field(input.Field))
                        return Error(400, "invalid_operation");
                    pending = null;
                }
            }
            else
                pending = BuildRequest(input, wit, item, team, additional);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return Error(400, "invalid_operation");
        }

        using var request = pending;
        if (request is null && !contentRequest && !childRequest && !(typeField && Field(input.Field)))
            return Error(400, "invalid_operation");

        try
        {
            if (request?.Method == HttpMethod.Get)
                return await RespondAsync(input.Operation, request, auth, cancellationToken);

            // Resolve type-specific metadata and writes only inside the requested team.
            var (status, snapshot) = await ReadAsync(item + Version + "&$expand=Relations", auth, cancellationToken);
            if (status != 200)
                return Error(status, "item_unavailable");
            if (snapshot["id"]?.GetValue<int>() != input.WorkItemId || snapshot["fields"] is not JsonObject fields
                || !string.Equals(fields["System.TeamProject"]?.GetValue<string>(), input.Project, StringComparison.OrdinalIgnoreCase))
                return Error(403, "wrong_project");
            if ((request?.Method == HttpMethod.Patch || input.Operation == "previewCreate" || contentRequest && input.Revision.HasValue) && snapshot["rev"]?.GetValue<int>() != input.Revision)
                return Error(409, "revision_changed");

            var (areaStatus, settings) = await ReadAsync(team + "/teamsettings/teamfieldvalues" + Version, auth, cancellationToken);
            if (areaStatus != 200)
                return Error(areaStatus, "team_unavailable");
            if (!TeamIncludes(settings, fields["System.AreaPath"]?.GetValue<string>()))
                return Error(403, "outside_team");

            if (contentRequest)
                return await ContentAsync(input, wit, team, snapshot, settings, description, auth, cancellationToken);

            if (input.Operation == "creationField")
            {
                var path = $"{wit}/workitemtypes/{Uri.EscapeDataString(childType!)}/fields";
                using var metadata = new HttpRequestMessage(HttpMethod.Get, TypeFieldUrl(path, input.Field!));
                return await RespondAsync(input.Operation, metadata, auth, cancellationToken);
            }

            if (typeField || additional is not null)
            {
                var kind = fields["System.WorkItemType"]?.GetValue<string>();
                if (!Segment(kind))
                    return Error(400, "invalid_item_type");

                var typeFields = $"{wit}/workitemtypes/{Uri.EscapeDataString(kind)}/fields";
                if (typeField && input.Field is not null)
                {
                    using var metadata = new HttpRequestMessage(HttpMethod.Get, TypeFieldUrl(typeFields, input.Field));
                    return await RespondAsync(input.Operation, metadata, auth, cancellationToken);
                }

                if (additional is null || input.Board is null)
                    return Error(400, "invalid_operation");
                var (boardStatus, board) = await ReadAsync(BoardUrl(team, input.Board), auth, cancellationToken);
                if (boardStatus != 200)
                    return Error(boardStatus, "board_unavailable");
                if (!ForwardMove(input, board, fields, kind))
                    return Error(400, "invalid_transition");

                // Bound parallel metadata reads without multiplying a full round trip by every field.
                foreach (var batch in additional.Chunk(3))
                {
                    var checks = await Task.WhenAll(batch.Select(field =>
                        CheckFieldAsync(wit, typeFields, field.Key, field.Value, auth, cancellationToken)));
                    if (checks.FirstOrDefault(error => error is not null) is { } failure)
                        return failure;
                }
            }

            return request is null ? Error(400, "invalid_operation")
                : await RespondAsync(input.Operation, request, auth, cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            or FormatException or OperationCanceledException or ArgumentException)
        {
            return Error(502, "unconfirmed_response");
        }
    }

    private async Task<string> RespondAsync(string operation, HttpRequestMessage request,
        AuthenticationHeaderValue auth, CancellationToken cancellationToken)
    {
        var result = await SendAsync(request, auth, cancellationToken);
        var body = result.Status is 200 or 201 ? WorkflowBoardResponse.Select(operation, result.Body)
            : result.Status == 400 ? WorkflowBoardResponse.Validation(result.Body) : new JsonObject();
        return JsonSerializer.Serialize(new { status = result.Status, body });
    }

    private static bool Segment([NotNullWhen(true)] string? value) =>
        value is { Length: > 0 and <= 256 } and not "." and not ".." && value.Trim() == value
        && !value.Any(char.IsControl) && value.IndexOfAny(['/', '\\', '?', '#', '%', ':']) < 0;

    private static bool Field(string? name) =>
        name is not null && Regex.IsMatch(name, @"\ACustom\.[A-Za-z0-9_]{1,120}\z");

    private static bool TeamIncludes(JsonObject settings, string? area) =>
        !string.IsNullOrWhiteSpace(area)
        && settings["field"]?["referenceName"]?.GetValue<string>() == "System.AreaPath"
        && settings["values"] is JsonArray areas && areas.Any(row =>
            row?["value"]?.GetValue<string>() is { Length: > 0 } prefix &&
            (area.Equals(prefix, StringComparison.OrdinalIgnoreCase)
             || row["includeChildren"]?.GetValue<bool>() == true && area.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)));

    private static string BoardUrl(string team, string board) =>
        $"{team}/boards/{Uri.EscapeDataString(board)}{Version}";

    private static string TypeFieldUrl(string typeFields, string field) =>
        $"{typeFields}/{field}{Version}&$expand=All";

    // Process-specific sequencing belongs to the caller. Reject backward, ambiguous or
    // unmapped changes using the team's live board and the actual item type.
    private static bool ForwardMove(WorkflowBoardOperation input, JsonObject board, JsonObject fields, string kind)
    {
        if (board["name"]?.GetValue<string>() != input.Board || board["columns"] is not JsonArray columns
            || board["fields"]?["columnField"]?["referenceName"]?.GetValue<string>() is not { Length: > 0 } key
            || fields[key]?.GetValue<string>() is not { Length: > 0 } currentColumn
            || fields["System.State"]?.GetValue<string>() is not { Length: > 0 } currentState
            || currentState == input.State)
            return false;

        int source = -1, target = -1;
        for (var i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var state = column?["stateMappings"]?[kind]?.GetValue<string>();
            if (state == currentState && column?["name"]?.GetValue<string>() == currentColumn)
            {
                if (source >= 0) return false;
                source = i;
            }
            if (state == input.State)
            {
                if (target >= 0) return false;
                target = i;
            }
        }
        return source >= 0 && target > source;
    }

    private static HttpRequestMessage? BuildRequest(WorkflowBoardOperation input, string wit, string item,
        string team, Dictionary<string, string>? additional)
    {
        var path = input.Operation switch
        {
            "item" => item + Version + "&$expand=Relations",
            "areas" => team + "/teamsettings/teamfieldvalues" + Version,
            "board" when input.Board is not null => BoardUrl(team, input.Board),
            "field" when Field(input.Field) => $"{wit}/fields/{input.Field}{Version}",
            "update" when input.Revision > 0 => $"{item}/updates/{input.Revision}{Version}",
            "comments" => item + "/comments" + CommentsVersion + "&$top=50&order=desc",
            "comment" when input.CommentId > 0 => $"{item}/comments/{input.CommentId}{CommentsVersion}",
            _ => null
        };
        if (path is not null)
            return new HttpRequestMessage(HttpMethod.Get, path);

        if (input.Operation == "postComment" && input.Html is { Length: > 0 and <= 1048576 } html
            && !string.IsNullOrWhiteSpace(html))
        {
            return new HttpRequestMessage(HttpMethod.Post, item + "/comments" + CommentsVersion + "&format=html")
            {
                Content = JsonContent.Create(new { text = html })
            };
        }
        if (IsAssignment(input))
            return AssignmentRequest(input, item);

        if (additional is null)
            return null;
        var patch = new List<object>
        {
            new { op = "test", path = "/rev", value = input.Revision },
            new { op = "add", path = "/fields/System.State", value = input.State }
        };
        foreach (var (name, value) in additional)
            patch.Add(new { op = "add", path = "/fields/" + name, value });

        return new HttpRequestMessage(HttpMethod.Patch, item + Version + (input.Operation == "previewMove" ? "&validateOnly=true" : ""))
        {
            Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json")
        };
    }

    private static bool ValidChildFields(JsonObject fields)
    {
        if (fields.Count is 0 or > 32 || !fields.ContainsKey("System.Title"))
            return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, node) in fields)
        {
            if (!names.Add(name) || node is not JsonValue value || !value.TryGetValue<string>(out var text)
                || string.IsNullOrWhiteSpace(text) || text.Length > 131072)
                return false;
            if (name is "System.Title" or "System.Description" or "System.Tags" or
                "System.AreaPath" or "System.IterationPath" or "Microsoft.VSTS.Common.AcceptanceCriteria")
                continue;
            if (!Field(name) || Regex.IsMatch(name, "credential|password|secret|token|signature",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return false;
        }
        return true;
    }

    // This operation cannot persist a child. Only create_work_item can perform the later write.
    private static HttpRequestMessage PreviewChild(string wit, string item, string type, JsonObject fields)
    {
        var patch = fields.Select(pair => (object)new
        {
            op = "add",
            path = "/fields/" + pair.Key,
            value = pair.Value
        }).ToList();
        patch.Add(new
        {
            op = "add",
            path = "/relations/-",
            value = new { rel = "System.LinkTypes.Hierarchy-Reverse", url = item }
        });
        var path = $"{wit}/workitems/${Uri.EscapeDataString(type)}{Version}&validateOnly=true";
        return new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json")
        };
    }

    private static bool IsAssignment(WorkflowBoardOperation input) =>
        input.Operation is "previewAssign" or "assign";

    private static HttpRequestMessage? AssignmentRequest(WorkflowBoardOperation input, string item)
    {
        if (input.Revision is not > 0 || input.FieldsJson is not { Length: > 0 and <= 1024 }
            || input.State is not null || input.CommentId is not null || input.Field is not null || input.Html is not null)
            return null;

        using var document = JsonDocument.Parse(input.FieldsJson);
        var fields = document.RootElement;
        if (fields.ValueKind != JsonValueKind.Object || fields.EnumerateObject().Count() != 1
            || !fields.TryGetProperty("System.AssignedTo", out var target) || target.ValueKind != JsonValueKind.String
            || target.GetString() is not { Length: > 0 and <= 254 } email
            || email.Any(char.IsControl) || email.Any(char.IsWhiteSpace)
            || !System.Net.Mail.MailAddress.TryCreate(email, out var parsed) || parsed.Address != email)
            return null;

        // Both operations use the same revision guard. The caller re-reads the assignee after the write.
        var patch = new object[]
        {
            new { op = "test", path = "/rev", value = input.Revision },
            new { op = "add", path = "/fields/System.AssignedTo", value = email }
        };
        var uri = item + Version + (input.Operation == "previewAssign" ? "&validateOnly=true" : "");
        return new HttpRequestMessage(HttpMethod.Patch, uri)
        {
            Content = new StringContent(JsonSerializer.Serialize(patch), Encoding.UTF8, "application/json-patch+json")
        };
    }

    private static Dictionary<string, string>? MovementFields(WorkflowBoardOperation input)
    {
        if (input.Board is null || input.Revision is not > 0 || input.State is not { Length: > 0 and <= 256 } state
            || state.Trim() != state || state.Any(char.IsControl) || input.FieldsJson?.Length > 262144)
            return null;

        var fields = JsonSerializer.Deserialize<JsonElement>(input.FieldsJson ?? "{}");
        if (fields.ValueKind != JsonValueKind.Object)
            return null;

        var additional = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in fields.EnumerateObject())
        {
            if (additional.Count >= 24 || !Field(property.Name)
                || Regex.IsMatch(property.Name, "credential|password|secret|token|signature|permission|approval|identity|assigned|owner",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                || property.Value.ValueKind != JsonValueKind.String
                || property.Value.GetString() is not { Length: > 0 and <= 131072 } value
                || string.IsNullOrWhiteSpace(value) || !additional.TryAdd(property.Name, value))
                return null;
        }
        return additional;
    }

    private async Task<string?> CheckFieldAsync(string wit, string typeFields, string name, string value,
        AuthenticationHeaderValue auth, CancellationToken ct)
    {
        var (status, info) = await ReadAsync($"{wit}/fields/{name}{Version}", auth, ct);
        if (status != 200)
            return Error(status, "field_unavailable");

        var type = info["type"]?.GetValue<string>();
        if (info["referenceName"]?.GetValue<string>() != name || info["isIdentity"]?.GetValue<bool>() == true
            || info["readOnly"]?.GetValue<bool>() == true || type is not ("string" or "plainText" or "html")
            || type == "string" && (value.Length > 255 || value.Any(char.IsControl) || value.IndexOfAny(['<', '>']) >= 0))
            return UnsupportedField(name);

        var (typeStatus, metadata) = await ReadAsync(TypeFieldUrl(typeFields, name), auth, ct);
        if (typeStatus != 200)
            return Error(typeStatus, "field_unavailable");
        if (metadata["referenceName"]?.GetValue<string>() != name
            || metadata["readOnly"]?.GetValue<bool>() == true || metadata["isIdentity"]?.GetValue<bool>() == true)
            return UnsupportedField(name);

        if (metadata["allowedValues"] is JsonArray { Count: > 0 } choices
            && !choices.Any(v => v?.GetValue<string>() == value))
        {
            // Preserve the rule shape used by clients to prompt for a valid choice.
            var rule = new { fieldReferenceName = name, fieldStatusFlags = "InvalidListValue" };
            var body = new { typeKey = "RuleValidationException", customProperties = new { RuleValidationErrors = new[] { rule } } };
            return JsonSerializer.Serialize(new { status = 400, body });
        }

        return null;
    }

    private static string UnsupportedField(string name) =>
        JsonSerializer.Serialize(new { status = 400, body = new { code = "unsupported_field", field = name } });

    private async Task<(int Status, JsonObject Body)> ReadAsync(string url, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await SendAsync(request, auth, ct);
    }

    private async Task<(int Status, JsonObject Body)> SendAsync(HttpRequestMessage request, AuthenticationHeaderValue auth, CancellationToken ct)
    {
        request.Headers.Authorization = auth;
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Add("X-TFS-FedAuthRedirect", "Suppress");
        using var response = await http.SendAsync(request, ct);
        var status = (int)response.StatusCode;
        if (status is not (200 or 201 or 400) || response.Content.Headers.ContentType?.MediaType != "application/json")
            return (status is 200 or 201 ? 502 : status, new JsonObject());
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return (status, body ?? throw new JsonException());
    }

    private static string Error(int status, string code) => JsonSerializer.Serialize(new { status, body = new { code } });
}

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
    string Board = "Delivery Flow", string? Field = null, int? Revision = null, int? CommentId = null,
    string? State = null, string? FieldsJson = null, string? Html = null);

/// <summary>
/// Each route is constructed here from validated segments. The caller cannot supply a URL,
/// HTTP headers, JSON Patch operations, rule overrides or credentials.
/// </summary>
public sealed class WorkflowBoardClient(HttpClient http, IOptions<AzureDevOpsOptions> options)
{
    private const string CommentsVersion = "?api-version=7.1-preview.4";
    private const string Version = "?api-version=7.1";
    private const string Evidence = "Custom.ExperimentEvidenceStandard";
    private const string Observed = "Custom.ObservedResultStandard";
    private const string Success = "Custom.SuccessStandard";
    private const string Proceed = "Custom.ProceedExperimentStandard";
    private static readonly string[] States = ["New", "Requirements Analysis", "Technical Analysis", "Execution", "Validation", "Closed"];
    private static readonly HashSet<string> MeasurementFields =
    [
        "Custom.MetricDescriptionStandard", "Custom.TargetStandard", "Custom.MetricUnitofMeasurementStandard",
        "Custom.MetricOfficialSourceStandard", "Custom.AIAcceleratedStandard", "Custom.AIToolStandard",
        "Custom.TypeofAIAssistanceDeliveryStandard", "Custom.AIStageDeliveryStandard", "Custom.AIOtherToolStandard",
        "Custom.ADRRequireStandard", "Custom.Link"
    ];

    public async Task<string> ExecuteAsync(WorkflowBoardOperation input, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(input.Organization ?? "", @"\A[A-Za-z0-9-]{1,50}\z")
            || !Segment(input.Project) || !Segment(input.Team) || !Segment(input.Board) || input.WorkItemId <= 0)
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

        // The desktop waits 15 seconds for a tool call. Bound the complete read-check-patch
        // sequence so it can still receive an unconfirmed result and reconcile by reading.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (IsAssignment(input))
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
        cancellationToken = deadline.Token;

        try
        {
            using var request = BuildRequest(input, wit, item, team);
            if (request is null)
                return Error(400, "invalid_operation");

            if (request.Method != HttpMethod.Get)
            {
                // Recheck the exact project and team on the MCP before any publication.
                var (status, snapshot) = await ReadAsync(item + Version + "&$expand=Relations", auth, cancellationToken);
                if (status != 200)
                    return Error(status, "item_unavailable");
                if (snapshot["id"]?.GetValue<int>() != input.WorkItemId || snapshot["fields"] is not JsonObject fields
                    || !string.Equals(fields["System.TeamProject"]?.GetValue<string>(), input.Project, StringComparison.OrdinalIgnoreCase))
                    return Error(403, "wrong_project");
                if (request.Method == HttpMethod.Patch)
                {
                    if (snapshot["rev"]?.GetValue<int>() != input.Revision)
                        return Error(409, "revision_changed");
                    if (!IsAssignment(input) && !CanMove(input, snapshot, fields))
                        return Error(400, "invalid_transition");
                }

                var (areaStatus, settings) = await ReadAsync(team + "/teamsettings/teamfieldvalues" + Version, auth, cancellationToken);
                if (areaStatus != 200)
                    return Error(areaStatus, "team_unavailable");
                if (!TeamIncludes(settings, fields["System.AreaPath"]?.GetValue<string>()))
                    return Error(403, "outside_team");
                if (request.Method == HttpMethod.Patch && !IsAssignment(input) && input.FieldsJson is not null)
                {
                    foreach (var property in JsonSerializer.Deserialize<JsonElement>(input.FieldsJson).EnumerateObject())
                    {
                        if (property.Name is Evidence or Observed or Proceed or Success)
                            continue;
                        if (fields[property.Name] is not null && fields[property.Name]?.ToString() != ""
                            || !MeasurementFields.Contains(property.Name) &&
                            !await RequiredTextAsync(input, property, auth, wit, item, cancellationToken))
                            return JsonSerializer.Serialize(new { status = 400, body = new { code = "unsupported_field", field = property.Name } });
                    }
                }
            }

            var result = await SendAsync(request, auth, cancellationToken);
            var body = result.Status is 200 or 201 ? WorkflowBoardResponse.Select(input.Operation, result.Body)
                : result.Status == 400 ? WorkflowBoardResponse.Validation(result.Body) : new JsonObject();
            return JsonSerializer.Serialize(new { status = result.Status, body });
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or InvalidOperationException
            or FormatException or OperationCanceledException or ArgumentException)
        {
            // Never return provider exceptions, credentials or raw validation values.
            return Error(502, "unconfirmed_response");
        }
    }

    private static bool Segment(string? value) =>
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

    private static bool CanMove(WorkflowBoardOperation input, JsonObject data, JsonObject fields)
    {
        var index = Array.IndexOf(States, input.State);
        return index > 0 && fields["System.State"]?.GetValue<string>() == States[index - 1]
            && fields["System.WorkItemType"]?.GetValue<string>() == "Experiment"
            && fields["Custom.BlockedStandard"]?.GetValue<bool>() != true
            && (data["relations"] is not JsonArray links ||
                !links.Any(link => link?["rel"]?.GetValue<string>() == "System.LinkTypes.Dependency-Reverse"))
            && (input.State != "Closed" || PreservesDecisions(input, fields));
    }

    private static bool PreservesDecisions(WorkflowBoardOperation input, JsonObject fields)
    {
        // Patch already requires both decisions. A failed experiment can close, but
        // the host must never reverse a recorded result or a pilot decision.
        var closing = JsonSerializer.Deserialize<JsonElement>(input.FieldsJson!);
        return Matches(Success) && Matches(Proceed);

        bool Matches(string key) => fields[key]?.GetValue<string>() is null or ""
            || fields[key]!.GetValue<string>() == closing.GetProperty(key).GetString();
    }

    private static HttpRequestMessage? BuildRequest(WorkflowBoardOperation input, string wit, string item, string team)
    {
        var path = input.Operation switch
        {
            "item" => item + Version + "&$expand=Relations",
            "areas" => team + "/teamsettings/teamfieldvalues" + Version,
            "board" => team + "/boards/" + Uri.EscapeDataString(input.Board) + Version,
            "field" when Field(input.Field) => $"{wit}/fields/{input.Field}{Version}",
            "typeField" when Field(input.Field) => $"{wit}/workitemtypes/Experiment/fields/{input.Field}{Version}&$expand=All",
            "update" when input.Revision > 0 => $"{item}/updates/{input.Revision}{Version}",
            "comments" => item + "/comments" + CommentsVersion + "&$top=50&order=desc",
            "comment" when input.CommentId > 0 => $"{item}/comments/{input.CommentId}{CommentsVersion}",
            _ => null
        };
        if (path is not null)
            return new HttpRequestMessage(HttpMethod.Get, path);

        if (input.Operation == "postComment" && input.Html is { Length: > 0 and <= 1048576 } html
            && Regex.IsMatch(html, @"\bWF-[0-9a-f]{32}\b") && html.Contains("data:image/png;base64,", StringComparison.Ordinal))
        {
            return new HttpRequestMessage(HttpMethod.Post, item + "/comments" + CommentsVersion + "&format=html")
            {
                Content = JsonContent.Create(new { text = html })
            };
        }
        if (IsAssignment(input))
            return AssignmentRequest(input, item);

        if (input.Operation is not ("previewMove" or "move") || input.Board != "Delivery Flow"
            || input.Revision is not > 0 || Array.IndexOf(States, input.State) < 1)
            return null;
        var patch = Patch(input);
        return patch is null ? null : new HttpRequestMessage(HttpMethod.Patch,
            item + Version + (input.Operation == "previewMove" ? "&validateOnly=true" : ""))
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

    private static List<object>? Patch(WorkflowBoardOperation input, string? omit = null)
    {
        if (input.FieldsJson?.Length > 262144)
            return null;
        var fields = JsonSerializer.Deserialize<JsonElement>(input.FieldsJson ?? "{}");
        if (fields.ValueKind != JsonValueKind.Object)
            return null;
        var patch = new List<object>
        {
            new { op = "test", path = "/rev", value = input.Revision },
            new { op = "add", path = "/fields/System.State", value = input.State }
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in fields.EnumerateObject())
        {
            if (property.Name == omit)
                continue;
            if (seen.Count >= 24 || !seen.Add(property.Name) || property.Value.ValueKind != JsonValueKind.String
                || property.Value.GetString() is not { Length: > 0 } value)
                return null;
            var allowed = property.Name switch
            {
                Success or Proceed => input.State == "Closed" && value is "Yes" or "No",
                Evidence => input.State is "Validation" or "Closed" && value.Length <= 131072 && !string.IsNullOrWhiteSpace(value),
                Observed => input.State is "Validation" or "Closed" && value.Length <= 255 && !string.IsNullOrWhiteSpace(value),
                _ => Field(property.Name) && !Regex.IsMatch(property.Name,
                    "approv|aprov|success|proceed|evidence|observedresult|blocked|owner|identity|assigned|permission|score|migrat|ignored|credential|password|secret|token|signature",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && value.Length <= 255
                    && !value.Any(char.IsControl) && value.IndexOfAny(['<', '>']) < 0
            };
            if (!allowed)
                return null;
            patch.Add(new { op = "add", path = "/fields/" + property.Name, value });
        }
        if (input.State == "Closed" && !seen.IsSupersetOf([Observed, Evidence, Success, Proceed]))
            return null;
        return patch;
    }

    // A client cannot extend the field allowlist. Azure must reject this exact
    // transition without the new field, and the live schema must permit the value.
    private async Task<bool> RequiredTextAsync(WorkflowBoardOperation input, JsonProperty property,
        AuthenticationHeaderValue auth, string wit, string item, CancellationToken ct)
    {
        var field = property.Name;
        var (status, info) = await ReadAsync($"{wit}/fields/{field}{Version}", auth, ct);
        if (status != 200 || info["referenceName"]?.GetValue<string>() != field
            || info["type"]?.GetValue<string>() != "string" || info["isIdentity"]?.GetValue<bool>() == true
            || info["readOnly"]?.GetValue<bool>() == true)
            return false;
        var (typeStatus, metadata) = await ReadAsync($"{wit}/workitemtypes/Experiment/fields/{field}{Version}&$expand=All", auth, ct);
        if (typeStatus != 200 || metadata["referenceName"]?.GetValue<string>() != field
            || metadata["allowedValues"] is JsonArray { Count: > 0 } choices
            && !choices.Any(v => v?.GetValue<string>() == property.Value.GetString()))
            return false;

        using var preview = new HttpRequestMessage(HttpMethod.Patch, item + Version + "&validateOnly=true")
        {
            Content = new StringContent(JsonSerializer.Serialize(Patch(input, field)), Encoding.UTF8, "application/json-patch+json")
        };
        var (previewStatus, errors) = await SendAsync(preview, auth, ct);
        return previewStatus == 400 && WorkflowBoardResponse.Validation(errors)["customProperties"]?["RuleValidationErrors"] is JsonArray rules
            && rules.Any(rule => rule?["fieldReferenceName"]?.GetValue<string>() == field &&
                rule["fieldStatusFlags"]?.GetValue<string>().Split(',', StringSplitOptions.TrimEntries)
                    .Any(flag => flag.Equals("Required", StringComparison.OrdinalIgnoreCase)
                         || flag.Equals("InvalidEmpty", StringComparison.OrdinalIgnoreCase)) == true);
    }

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

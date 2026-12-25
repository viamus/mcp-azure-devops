using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;
using Viamus.Azure.Devops.Mcp.Server.Tools;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Tools;

public sealed class WorkflowBoardToolsTests
{
    private const string Item = """{"id":42,"rev":7,"fields":{"System.TeamProject":"One P","System.AreaPath":"One P\\Team","System.State":"New","System.WorkItemType":"Experiment","WEF_123_Kanban.Column":"Backlog","System.Description":"private","Custom.Password":"private"},"relations":[{"rel":"Related","url":"private"}]}""";
    private const string Area = """{"field":{"referenceName":"System.AreaPath"},"values":[{"value":"One P","includeChildren":true}]}""";
    private readonly Handler _handler = new();
    private readonly WorkflowBoardClient _client;
    private readonly WorkflowBoardOperation _preview = new("org", "One P", "Team", 42, "previewMove",
        Revision: 7, State: "Requirements Analysis", FieldsJson: """{"Custom.MetricDescriptionStandard":"Duration"}""");

    public WorkflowBoardToolsTests()
    {
        _client = new WorkflowBoardClient(new HttpClient(_handler), Options.Create(new AzureDevOpsOptions
        {
            OrganizationUrl = "https://dev.azure.com/org/",
            PersonalAccessToken = "local-test-credential"
        }));
    }

    [Theory]
    [InlineData("item", "/_apis/wit/workitems/42?api-version=7.1&$expand=Relations")]
    [InlineData("areas", "/Team/_apis/work/teamsettings/teamfieldvalues?api-version=7.1")]
    [InlineData("board", "/Team/_apis/work/boards/Delivery%20Flow?api-version=7.1")]
    [InlineData("typeField", "/_apis/wit/workitemtypes/Experiment/fields/Custom.Unit?api-version=7.1&$expand=All")]
    [InlineData("field", "/_apis/wit/fields/Custom.Unit?api-version=7.1")]
    [InlineData("update", "/_apis/wit/workitems/42/updates/7?api-version=7.1")]
    [InlineData("comment", "/_apis/wit/workitems/42/comments/101?api-version=7.1-preview.4")]
    [InlineData("comments", "/_apis/wit/workitems/42/comments?api-version=7.1-preview.4&$top=50&order=desc")]
    public async Task UsesOnlyBoundReadRoutes(string operation, string path)
    {
        _handler.Replies.Enqueue((200, Item));
        var response = await new WorkflowBoardTools(_client)
            .WorkflowBoardRequest("org", "One P", "Team", 42, Enum.Parse<WorkflowAction>(operation), field: "Custom.Unit", revision: 7, commentId: 101);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://dev.azure.com/org/One%20P" + path, request.Url);
        Assert.DoesNotContain("private", response);
        if (operation == "item")
            Assert.Contains("WEF_123_Kanban.Column", response);
    }

    [Fact]
    public async Task InvalidScopeRevisionFieldOrPathIsRejectedLocally()
    {
        WorkflowBoardOperation[] rejected =
        [
            _preview with { Organization = "unconfigured" }, _preview with { Organization = "org/elsewhere" },
            _preview with { Organization = "org\n" }, _preview with { Project = ".." }, _preview with { Board = "/x" },
            _preview with { Team = "%2e%2e" }, _preview with { Team = "T?bypassRules=true" },
            _preview with { Operation = "field", Field = "Custom.Metric/../" }, _preview with { Revision = null },
            _preview with { State = "New" }, _preview with { Operation = "postComment", Html = "raw" },
            _preview with { FieldsJson = """{"System.AssignedTo":"somebody"}""" },
            _preview with { FieldsJson = """{"Custom.SuccessStandard":"Yes"}""" },
            _preview with { FieldsJson = """{"Custom.TargetStandard":"a","Custom.TargetStandard":"b"}""" },
            _preview with { Operation = "PATCH" }
        ];
        foreach (var input in rejected)
        {
            var result = JsonNode.Parse(await _client.ExecuteAsync(input, default));
            Assert.True(result!["status"]!.GetValue<int>() is 400 or 403);
        }
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("previewMove", true)]
    [InlineData("move", false)]
    public async Task MovementIsConditionalAndOnlyPreviewIsDryRun(string operation, bool preview)
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8}"""));
        var response = JsonNode.Parse(await _client.ExecuteAsync(_preview with { Operation = operation }, default));
        Assert.Equal(200, response!["status"]!.GetValue<int>());
        Assert.Equal(8, response["body"]!["rev"]!.GetValue<int>());
        var request = _handler.Requests.Last();
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal(preview, request.Url.Contains("validateOnly=true"));
        Assert.Equal("application/json-patch+json", request.ContentType);
        var patch = JsonNode.Parse(request.Body!)!.AsArray();
        Assert.Equal(3, patch.Count);
        Assert.Equal("test", patch[0]!["op"]!.GetValue<string>());
        Assert.Equal("/rev", patch[0]!["path"]!.GetValue<string>());
        Assert.Equal(7, patch[0]!["value"]!.GetValue<int>());
        Assert.Equal("/fields/System.State", patch[1]!["path"]!.GetValue<string>());
        Assert.Equal("/fields/Custom.MetricDescriptionStandard", patch[2]!["path"]!.GetValue<string>());
    }

    private static WorkflowBoardOperation Assignment(string operation = "assign") =>
        new("org", "One P", "Team", 42, operation, Revision: 7,
            FieldsJson: """{"System.AssignedTo":"executor@example.org"}""");

    [Theory]
    [InlineData("previewAssign", true)]
    [InlineData("assign", false)]
    public async Task AssignmentOnlyPatchesTheAssigneeAtTheExpectedRevision(string operation, bool preview)
    {
        var snapshot = JsonNode.Parse(Item)!;
        snapshot["fields"]!["System.WorkItemType"] = "Technical Feature";
        snapshot["fields"]!["System.AssignedTo"] = "prior@example.org";
        _handler.Replies.Enqueue((200, snapshot.ToJsonString()));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8,"fields":{"System.Description":"private"}}"""));

        var result = await _client.ExecuteAsync(Assignment(operation), default);
        Assert.Equal(200, JsonNode.Parse(result)!["status"]!.GetValue<int>());
        Assert.DoesNotContain("private", result);
        var request = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal("https://dev.azure.com/org/One%20P/_apis/wit/workitems/42?api-version=7.1"
            + (preview ? "&validateOnly=true" : ""), request.Url);
        Assert.Equal("application/json-patch+json", request.ContentType);
        var patch = JsonNode.Parse(request.Body!)!.AsArray();
        Assert.Equal(2, patch.Count);
        Assert.Equal("test", patch[0]!["op"]!.GetValue<string>());
        Assert.Equal("/rev", patch[0]!["path"]!.GetValue<string>());
        Assert.Equal(7, patch[0]!["value"]!.GetValue<int>());
        Assert.Equal("add", patch[1]!["op"]!.GetValue<string>());
        Assert.Equal("/fields/System.AssignedTo", patch[1]!["path"]!.GetValue<string>());
        Assert.Equal("executor@example.org", patch[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task AssignmentRejectsUnexpectedFieldsOrAnInvalidIdentityBeforeCallingAzure()
    {
        var input = Assignment();
        WorkflowBoardOperation[] invalid =
        [
            input with { Revision = null }, input with { State = "Execution" },
            input with { FieldsJson = null }, input with { FieldsJson = "{}" },
            input with { FieldsJson = """{"System.AssignedTo":"Name <a@example.org>"}""" },
            input with { FieldsJson = """{"System.AssignedTo":"not-an-email"}""" },
            input with { FieldsJson = """{"System.AssignedTo":"a@example.org","System.State":"Closed"}""" },
            input with { FieldsJson = """{"System.AssignedTo":"a@example.org","System.AssignedTo":"b@example.org"}""" }
        ];
        foreach (var candidate in invalid)
            Assert.Contains("invalid_operation", await _client.ExecuteAsync(candidate, default));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task AssignmentChecksRevisionProjectAndTeamBeforePatch()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Item.Replace("One P", "Other")));
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area.Replace("One P", "Other")));
        Assert.Contains("revision_changed", await _client.ExecuteAsync(Assignment() with { Revision = 6 }, default));
        Assert.Contains("wrong_project", await _client.ExecuteAsync(Assignment(), default));
        Assert.Contains("outside_team", await _client.ExecuteAsync(Assignment(), default));
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task ItemProjectsAssigneeEmailWithoutUserProfileOrLinks()
    {
        var snapshot = JsonNode.Parse(Item)!;
        snapshot["fields"]!["System.AssignedTo"] = new JsonObject
        {
            ["uniqueName"] = "executor@example.org",
            ["displayName"] = "private",
            ["imageUrl"] = "private"
        };
        _handler.Replies.Enqueue((200, snapshot.ToJsonString()));
        var result = await _client.ExecuteAsync(Assignment("item") with { FieldsJson = null }, default);
        Assert.Equal("executor@example.org", JsonNode.Parse(result)!["body"]!["fields"]!["System.AssignedTo"]!["uniqueName"]!.GetValue<string>());
        Assert.DoesNotContain("private", result);
    }

    private static JsonObject Closure(string success = "No", string proceed = "No") => new()
    {
        ["Custom.ObservedResultStandard"] = "2/3 tests completed",
        ["Custom.ExperimentEvidenceStandard"] = "<div>Report WF-42</div>",
        ["Custom.SuccessStandard"] = success,
        ["Custom.ProceedExperimentStandard"] = proceed
    };

    private static JsonObject InValidation()
    {
        var snapshot = JsonNode.Parse(Item)!.AsObject();
        var fields = snapshot["fields"]!.AsObject();
        fields["System.State"] = "Validation";
        fields["Custom.FeasibilityExperimentStandard"] = false;
        fields["Custom.ObservedResultStandard"] = "Previous attempt";
        fields["Custom.ExperimentEvidenceStandard"] = "<div>Previous evidence</div>";
        return snapshot;
    }

    [Theory]
    [InlineData("previewMove", "Yes", "Yes")]
    [InlineData("move", "Yes", "No")]
    [InlineData("previewMove", "No", "Yes")]
    [InlineData("move", "No", "No")]
    public async Task ClosureCarriesEvidenceAndIndependentDecisions(string operation, string success, string proceed)
    {
        var snapshot = InValidation();
        if (operation == "move")
        {
            snapshot["fields"]!["Custom.SuccessStandard"] = success;
            snapshot["fields"]!["Custom.ProceedExperimentStandard"] = proceed;
        }
        _handler.Replies.Enqueue((200, snapshot.ToJsonString()));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8}"""));
        var fields = Closure(success, proceed);
        var input = _preview with { State = "Closed", Operation = operation, FieldsJson = fields.ToJsonString() };
        var result = JsonNode.Parse(await _client.ExecuteAsync(input, default));
        Assert.Equal(200, result!["status"]!.GetValue<int>());
        var request = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal(operation == "previewMove", request.Url.Contains("validateOnly=true"));
        var patch = JsonNode.Parse(request.Body!)!.AsArray();
        Assert.Equal(6, patch.Count);
        Assert.Equal("/rev", patch[0]!["path"]!.GetValue<string>());
        Assert.Equal("Closed", patch[1]!["value"]!.GetValue<string>());
        foreach (var field in fields)
            Assert.Contains(patch, op => op!["path"]!.GetValue<string>() == "/fields/" + field.Key
                && op["value"]!.GetValue<string>() == field.Value!.GetValue<string>());
    }

    [Theory]
    [InlineData("Custom.SuccessStandard", "Yes")]
    [InlineData("Custom.ProceedExperimentStandard", "Yes")]
    [InlineData("System.State", "Execution")]
    [InlineData("System.WorkItemType", "User Story")]
    public async Task ClosurePreservesRecordedDecisionsAndCannotSkipValidation(string field, string value)
    {
        var snapshot = InValidation();
        snapshot["fields"]![field] = value;
        _handler.Replies.Enqueue((200, snapshot.ToJsonString()));
        var input = _preview with { State = "Closed", Operation = "move", FieldsJson = Closure().ToJsonString() };
        Assert.Contains("invalid_transition", await _client.ExecuteAsync(input, default));
        Assert.Equal(HttpMethod.Get, Assert.Single(_handler.Requests).Method);
    }

    [Fact]
    public async Task ClosureNeedsAllFourFieldsAndOnlyAcceptsExplicitDecisions()
    {
        var input = _preview with { State = "Closed", Operation = "move", FieldsJson = null };
        Assert.Contains("invalid_operation", await _client.ExecuteAsync(input, default));
        foreach (var (name, _) in Closure())
        {
            var fields = Closure();
            fields.Remove(name);
            Assert.Contains("invalid_operation", await _client.ExecuteAsync(input with { FieldsJson = fields.ToJsonString() }, default));
            fields[name] = name is "Custom.SuccessStandard" or "Custom.ProceedExperimentStandard" ? "Maybe" : "  ";
            Assert.Contains("invalid_operation", await _client.ExecuteAsync(input with { FieldsJson = fields.ToJsonString() }, default));
        }
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task PreventsConcurrentChangesSkippedStagesAndCrossTeamWrites()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area.Replace("One P", "Other")));
        Assert.Contains("revision_changed", await _client.ExecuteAsync(_preview with { Revision = 6 }, default));
        Assert.Contains("invalid_transition", await _client.ExecuteAsync(_preview with { State = "Execution" }, default));
        Assert.Contains("outside_team", await _client.ExecuteAsync(_preview, default));
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task ReturnsTheRequiredFieldAndRuleButNeverProviderText()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((400, """{"typeKey":"RuleValidationException","message":"private","customProperties":{"RuleValidationErrors":[{"FieldReferenceName":"Custom.Unit","FieldStatusFlags":"Required","InvalidValue":"private"}]}}"""));
        var response = await _client.ExecuteAsync(_preview, default);
        Assert.Contains("Custom.Unit", response);
        Assert.Contains("Required", response);
        Assert.DoesNotContain("private", response);
        Assert.Equal(400, JsonNode.Parse(response)!["status"]!.GetValue<int>());
    }

    [Fact]
    public async Task CommentUsesHtmlAndDoesNotReplayAfterUnknownOutcome()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        const string html = "<img src=\"data:image/png;base64,iVBORw0KGgo=\"/> WF-0123456789abcdef0123456789abcdef";
        var response = await _client.ExecuteAsync(_preview with { Operation = "postComment", Html = html }, default);
        Assert.Contains("unconfirmed_response", response);
        Assert.DoesNotContain("private", response);
        var post = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.EndsWith("&format=html", post.Url);
        Assert.Equal(html, JsonNode.Parse(post.Body!)!["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task UnknownFieldNeedsAnEmptyEditableTextFieldAndCurrentAzureRequirement()
    {
        var input = _preview with { FieldsJson = """{"Custom.ObservedCountUnit":"Count"}""" };
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"referenceName":"Custom.ObservedCountUnit","type":"string"}"""));
        _handler.Replies.Enqueue((200, """{"referenceName":"Custom.ObservedCountUnit","allowedValues":["Count"]}"""));
        _handler.Replies.Enqueue((400, """{"typeKey":"RuleValidationException","customProperties":{"fieldReferenceName":"Custom.ObservedCountUnit","fieldStatusFlags":"Required"}}"""));
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8}"""));
        var response = JsonNode.Parse(await _client.ExecuteAsync(input, default));
        Assert.Equal(200, response!["status"]!.GetValue<int>());
        var patches = _handler.Requests.Where(r => r.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, patches.Count);
        Assert.All(patches, p => Assert.Contains("validateOnly=true", p.Url));
        Assert.DoesNotContain("Custom.ObservedCountUnit", patches[0].Body);
        Assert.Contains("Custom.ObservedCountUnit", patches[1].Body);

        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"referenceName":"Custom.ObservedCountUnit","type":"string","readOnly":true}"""));
        var rejected = await _client.ExecuteAsync(input with { Operation = "move" }, default);
        Assert.Contains("unsupported_field", rejected);
        Assert.Contains("Custom.ObservedCountUnit", rejected);
        Assert.Equal(2, _handler.Requests.Count(r => r.Method == HttpMethod.Patch));
    }

    private sealed class Handler : HttpMessageHandler
    {
        public Queue<(int Status, string Json)> Replies { get; } = new();
        public List<(HttpMethod Method, string Url, string? Body, string? ContentType)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Content is null ? null
                : await request.Content.ReadAsStringAsync(cancellationToken), request.Content?.Headers.ContentType?.MediaType));
            if (!Replies.TryDequeue(out var response))
                throw new HttpRequestException("private");
            return new HttpResponseMessage((HttpStatusCode)response.Status)
            {
                Content = new StringContent(response.Json, System.Text.Encoding.UTF8, "application/json")
            };
        }
    }
}

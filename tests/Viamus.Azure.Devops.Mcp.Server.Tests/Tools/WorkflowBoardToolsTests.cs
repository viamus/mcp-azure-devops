using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;
using Viamus.Azure.Devops.Mcp.Server.Tools;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Tools;

public sealed class WorkflowBoardToolsTests
{
    private const string Item = """{"id":42,"rev":7,"fields":{"System.TeamProject":"One P","System.AreaPath":"One P\\Team","System.State":"Draft","System.WorkItemType":"Change Request","WEF_123_Kanban.Column":"Incoming","System.Description":"private","Custom.Password":"private"},"relations":[{"rel":"Related","url":"private"}]}""";
    private const string Area = """{"field":{"referenceName":"System.AreaPath"},"values":[{"value":"One P","includeChildren":true}]}""";
    private readonly Handler _handler = new();
    private readonly WorkflowBoardClient _client;
    private readonly WorkflowBoardOperation _preview = new("org", "One P", "Team", 42, "previewMove",
        Board: "Team Board", Revision: 7, State: "Ready", FieldsJson: """{"Custom.Measure":"Duration"}""");
    private const string Board = """
        {
          "name":"Team Board","fields":{"columnField":{"referenceName":"WEF_123_Kanban.Column"}},
          "columns":[
            {"name":"Earlier","stateMappings":{"Change Request":"Idea"}},
            {"name":"Incoming","stateMappings":{"Change Request":"Draft"}},
            {"name":"Next","stateMappings":{"Change Request":"Ready","Issue":"Open"}}
          ]
        }
        """;
    private const string Definition = """{"referenceName":"Custom.Measure","type":"string","readOnly":false}""";
    private const string TypeDefinition = """{"referenceName":"Custom.Measure","allowedValues":["Duration"]}""";

    private void QueueBoard(string board = Board, string item = Item)
    {
        _handler.Replies.Enqueue((200, item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, board));
    }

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
    [InlineData("board", "/Team/_apis/work/boards/Team%20Board?api-version=7.1")]
    [InlineData("field", "/_apis/wit/fields/Custom.Unit?api-version=7.1")]
    [InlineData("update", "/_apis/wit/workitems/42/updates/7?api-version=7.1")]
    [InlineData("comment", "/_apis/wit/workitems/42/comments/101?api-version=7.1-preview.4")]
    [InlineData("comments", "/_apis/wit/workitems/42/comments?api-version=7.1-preview.4&$top=50&order=desc")]
    public async Task UsesOnlyBoundReadRoutes(string operation, string path)
    {
        _handler.Replies.Enqueue((200, Item));
        var response = await new WorkflowBoardTools(_client)
            .WorkflowBoardRequest("org", "One P", "Team", 42, Enum.Parse<WorkflowAction>(operation), board: "Team Board", field: "Custom.Unit", revision: 7, commentId: 101);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://dev.azure.com/org/One%20P" + path, request.Url);
        Assert.DoesNotContain("private", response);
        if (operation == "item")
            Assert.Contains("WEF_123_Kanban.Column", response);
    }

    [Theory]
    [InlineData("Change Request", "Change%20Request")]
    [InlineData("Issue", "Issue")]
    public async Task TypeFieldResolvesTheScopedItemsActualType(string kind, string escaped)
    {
        _handler.Replies.Enqueue((200, Item.Replace("Change Request", kind)));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, TypeDefinition));
        var input = new WorkflowBoardOperation("org", "One P", "Team", 42, "typeField", Field: "Custom.Measure");
        var result = await _client.ExecuteAsync(input, default);
        Assert.Contains("Duration", result);
        Assert.EndsWith($"/workitemtypes/{escaped}/fields/Custom.Measure?api-version=7.1&$expand=All", _handler.Requests.Last().Url);
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task CannotUseATypeOrFieldAsAnArbitraryRoute()
    {
        _handler.Replies.Enqueue((200, Item.Replace("Change Request", "../other")));
        _handler.Replies.Enqueue((200, Area));
        var input = new WorkflowBoardOperation("org", "One P", "Team", 42, "typeField", Field: "Custom.Measure");
        Assert.Contains("invalid_item_type", await _client.ExecuteAsync(input, default));
        Assert.Contains("invalid_operation", await _client.ExecuteAsync(input with { Field = "../other" }, default));
        Assert.Equal(2, _handler.Requests.Count);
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
            _preview with { State = " " }, _preview with { Operation = "postComment", Html = " " },
            _preview with { Board = null }, _preview with { Operation = "board", Board = null },
            _preview with { FieldsJson = "{" }, _preview with { FieldsJson = "[]" },
            _preview with { FieldsJson = """{"System.AssignedTo":"somebody"}""" },
            _preview with { FieldsJson = """{"Custom.Password":"Yes"}""" },
            _preview with { FieldsJson = """{"Custom.Measure":"a","Custom.Measure":"b"}""" },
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
        QueueBoard();
        _handler.Replies.Enqueue((200, Definition));
        _handler.Replies.Enqueue((200, TypeDefinition));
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
        Assert.Equal("/fields/Custom.Measure", patch[2]!["path"]!.GetValue<string>());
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
        snapshot["fields"]!["System.WorkItemType"] = "Bug";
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

    [Fact]
    public async Task NoAdditionalFieldsAreMandatoryInTheClient()
    {
        QueueBoard();
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8}"""));
        var result = await _client.ExecuteAsync(_preview with { FieldsJson = null }, default);
        Assert.Equal(200, JsonNode.Parse(result)!["status"]!.GetValue<int>());
        var request = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.Equal(2, JsonNode.Parse(request.Body!)!.AsArray().Count);
    }

    [Fact]
    public async Task MovementUsesTheRealTypeBoardAndRichTextMetadata()
    {
        var board = Board.Replace("Team Board", "Issue Board").Replace("Change Request", "Incident");
        QueueBoard(board, Item.Replace("Change Request", "Incident"));
        _handler.Replies.Enqueue((200, Definition.Replace("string", "html")));
        _handler.Replies.Enqueue((200, """{"referenceName":"Custom.Measure"}"""));
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8}"""));
        var input = _preview with { Board = "Issue Board", FieldsJson = """{"Custom.Measure":"<p>Updated</p>"}""" };
        var result = await _client.ExecuteAsync(input, default);
        Assert.Equal(200, JsonNode.Parse(result)!["status"]!.GetValue<int>());
        Assert.Contains("/boards/Issue%20Board?", _handler.Requests[2].Url);
        Assert.Contains("/workitemtypes/Incident/fields/Custom.Measure?", _handler.Requests[4].Url);
        var patch = JsonNode.Parse(_handler.Requests.Last().Body!)!.AsArray();
        Assert.Equal("<p>Updated</p>", patch[2]!["value"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Idea")]
    [InlineData("Draft")]
    [InlineData("Open")]
    [InlineData("Unknown")]
    public async Task RejectsReverseUnchangedAndUnmappedStates(string state)
    {
        QueueBoard();
        Assert.Contains("invalid_transition", await _client.ExecuteAsync(_preview with { State = state }, default));
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task RejectsAmbiguousMappingsWrongBoardAndStaleColumn()
    {
        QueueBoard(Board.Replace("Idea", "Ready"));
        QueueBoard(Board.Replace("Team Board", "Another Board"));
        QueueBoard(Board, Item.Replace("Incoming", "Earlier"));
        for (var i = 0; i < 3; i++)
            Assert.Contains("invalid_transition", await _client.ExecuteAsync(_preview, default));
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Theory]
    [InlineData("readOnly", "true")]
    [InlineData("isIdentity", "true")]
    [InlineData("type", "\"integer\"")]
    [InlineData("referenceName", "\"Custom.Other\"")]
    public async Task UnsupportedFieldDefinitionsCannotCauseAPatch(string key, string replacement)
    {
        QueueBoard();
        var schema = JsonNode.Parse(Definition)!;
        schema[key] = JsonNode.Parse(replacement);
        _handler.Replies.Enqueue((200, schema.ToJsonString()));
        Assert.Contains("unsupported_field", await _client.ExecuteAsync(_preview, default));
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task FieldChoicesComeFromTheItemsOwnType()
    {
        QueueBoard();
        _handler.Replies.Enqueue((200, Definition));
        _handler.Replies.Enqueue((200, TypeDefinition.Replace("Duration", "Distance")));
        var response = JsonNode.Parse(await _client.ExecuteAsync(_preview, default))!;
        Assert.Equal(400, response["status"]!.GetValue<int>());
        var rule = response["body"]!["customProperties"]!["RuleValidationErrors"]![0]!;
        Assert.Equal("Custom.Measure", rule["fieldReferenceName"]!.GetValue<string>());
        Assert.Equal("InvalidListValue", rule["fieldStatusFlags"]!.GetValue<string>());
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task PreventsConcurrentAndCrossTeamWrites()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area.Replace("One P", "Other")));
        Assert.Contains("revision_changed", await _client.ExecuteAsync(_preview with { Revision = 6 }, default));
        Assert.Contains("outside_team", await _client.ExecuteAsync(_preview, default));
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task ReturnsTheRequiredFieldAndRuleButNeverProviderText()
    {
        QueueBoard();
        _handler.Replies.Enqueue((400, """{"typeKey":"RuleValidationException","message":"private","customProperties":{"RuleValidationErrors":[{"FieldReferenceName":"Custom.Unit","FieldStatusFlags":"Required","InvalidValue":"private"}]}}"""));
        var response = await _client.ExecuteAsync(_preview with { FieldsJson = "{}" }, default);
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
        const string html = "<p>Plain update</p>";
        var response = await _client.ExecuteAsync(_preview with { Operation = "postComment", Html = html }, default);
        Assert.Contains("unconfirmed_response", response);
        Assert.DoesNotContain("private", response);
        var post = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.EndsWith("&format=html", post.Url);
        Assert.Equal(html, JsonNode.Parse(post.Body!)!["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("Update")]
    [InlineData("  <strong>Updates</strong>  ")]
    public async Task CommentIsForwardedWithoutAnyBrandingRequirement(string html)
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((201, """{"id":12,"workItemId":42}"""));
        var input = new WorkflowBoardOperation("org", "One P", "Team", 42, "postComment", Html: html);
        var result = await _client.ExecuteAsync(input, default);
        Assert.Equal(201, JsonNode.Parse(result)!["status"]!.GetValue<int>());
        var request = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(html, JsonNode.Parse(request.Body!)!["text"]!.GetValue<string>());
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

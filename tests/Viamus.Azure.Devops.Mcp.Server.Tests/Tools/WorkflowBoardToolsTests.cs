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

    private static readonly WorkflowBoardOperation PreviewChild = new("org", "One P", "Team", 42, "previewCreate",
        Revision: 7, FieldsJson: """{"workItemType":"Child Type","fields":{"System.Title":"Child","Custom.Measure":"Duration"}}""");
    private static readonly WorkflowBoardOperation ChildField = new("org", "One P", "Team", 42, "creationField",
        Field: "Custom.Measure", FieldsJson: """{"workItemType":"Child Type"}""");

    [Fact]
    public async Task ChildPreviewOnlyValidatesAndLinksToTheCheckedParent()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, Item));

        var response = JsonNode.Parse(await _client.ExecuteAsync(PreviewChild, default))!;
        Assert.Equal(200, response["status"]!.GetValue<int>());
        Assert.Empty(response["body"]!.AsObject());
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Post }, _handler.Requests.Select(r => r.Method));
        var post = _handler.Requests.Last();
        const string items = "https://dev.azure.com/org/One%20P/_apis/wit/workitems/";
        Assert.Equal(items + "$Child%20Type?api-version=7.1&validateOnly=true", post.Url);
        Assert.Equal("application/json-patch+json", post.ContentType);
        var patch = JsonNode.Parse(post.Body!)!.AsArray();
        Assert.Equal(3, patch.Count);
        Assert.All(patch, op => Assert.Equal("add", op!["op"]!.GetValue<string>()));
        Assert.Equal("/fields/System.Title", patch[0]!["path"]!.GetValue<string>());
        Assert.Equal("Child", patch[0]!["value"]!.GetValue<string>());
        Assert.Equal("/fields/Custom.Measure", patch[1]!["path"]!.GetValue<string>());
        Assert.Equal("Duration", patch[1]!["value"]!.GetValue<string>());
        Assert.Equal("/relations/-", patch[2]!["path"]!.GetValue<string>());
        var parent = patch[2]!["value"]!;
        Assert.Equal("System.LinkTypes.Hierarchy-Reverse", parent["rel"]!.GetValue<string>());
        Assert.Equal(items + "42", parent["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task ChildPreviewReturnsValidationRulesWithoutProviderDetails()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((400, """{"typeKey":"RuleValidationException","message":"private","customProperties":{"RuleValidationErrors":[{"FieldReferenceName":"Custom.Unit","FieldStatusFlags":"Required","InvalidValue":"private"}]}}"""));
        var result = await _client.ExecuteAsync(PreviewChild, default);
        Assert.Equal(400, JsonNode.Parse(result)!["status"]!.GetValue<int>());
        Assert.Contains("Custom.Unit", result);
        Assert.Contains("Required", result);
        Assert.DoesNotContain("private", result);
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task CreationFieldReadsOnlyTheChildTypeMetadataAfterCheckingTheParent()
    {
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, """{"referenceName":"Custom.Measure","allowedValues":["Duration"],"helpText":"private"}"""));
        var result = await _client.ExecuteAsync(ChildField, default);
        var body = JsonNode.Parse(result)!["body"]!;
        Assert.Equal("Custom.Measure", body["referenceName"]!.GetValue<string>());
        Assert.Equal("Duration", body["allowedValues"]![0]!.GetValue<string>());
        Assert.DoesNotContain("private", result);
        Assert.EndsWith("/workitemtypes/Child%20Type/fields/Custom.Measure?api-version=7.1&$expand=All", _handler.Requests.Last().Url);
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
    }

    [Fact]
    public async Task ChildRequestsRejectInvalidFieldsRoutesAndOverridesBeforeCallingAzure()
    {
        WorkflowBoardOperation[] rejected =
        [
            PreviewChild with { Revision = null },
            PreviewChild with { FieldsJson = """{"workItemType":"Child?validateOnly=false","fields":{"System.Title":"Child"}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":"Child"},"validateOnly":false}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":"Child","System.Parent":"99"}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":"Child","/relations/-":"other"}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":"Child","Custom.Token":"value"}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":"Child","Custom.Unit":"a","Custom.UNIT":"b"}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":" "}}""" },
            PreviewChild with { FieldsJson = """{"workItemType":"Child","fields":{"System.Title":{"op":"remove"}}}""" },
            ChildField with { Field = "../other" },
            ChildField with { FieldsJson = """{"workItemType":"../other"}""" }
        ];
        foreach (var input in rejected)
            Assert.Contains("invalid_operation", await _client.ExecuteAsync(input, default));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task ChildPreviewStopsAtAChangedParentRevision()
    {
        _handler.Replies.Enqueue((200, Item));
        var result = JsonNode.Parse(await _client.ExecuteAsync(PreviewChild with { Revision = 6 }, default))!;
        Assert.Equal(409, result["status"]!.GetValue<int>());
        Assert.Equal("revision_changed", result["body"]!["code"]!.GetValue<string>());
        Assert.Equal(HttpMethod.Get, Assert.Single(_handler.Requests).Method);
    }

    [Theory]
    [InlineData("previewCreate")]
    [InlineData("creationField")]
    public async Task ChildRequestsStopBeforePreviewOrMetadataOutsideTheParentsTeam(string operation)
    {
        var request = operation == "previewCreate" ? PreviewChild : ChildField;
        _handler.Replies.Enqueue((200, Item));
        _handler.Replies.Enqueue((200, Area.Replace("One P", "Other")));
        var result = JsonNode.Parse(await _client.ExecuteAsync(request, default))!;
        Assert.Equal(403, result["status"]!.GetValue<int>());
        Assert.Equal("outside_team", result["body"]!["code"]!.GetValue<string>());
        Assert.Equal(2, _handler.Requests.Count);
        Assert.All(_handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));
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

    private const string Child = """
        {"id":42,"rev":7,"fields":{"System.TeamProject":"One P","System.AreaPath":"One P\\Team",
        "System.Parent":9,"System.Title":"Example","System.WorkItemType":"Task","System.State":"Open",
        "System.Description":"<p>Original</p>","Microsoft.VSTS.Common.AcceptanceCriteria":"<p>Criteria</p>",
        "Custom.Secret":"private","System.AssignedTo":"private"}}
        """;
    private const string Parent = """
        {"id":9,"fields":{"System.TeamProject":"One P","System.AreaPath":"One P\\Team",
        "System.WorkItemType":"Change Request","System.State":"Draft"}}
        """;

    private readonly WorkflowBoardOperation _content = new("org", "One P", "Team", 42, "content", Board: "Team Board");

    private void QueueContent(string child = Child, string parent = Parent, string board = Board)
    {
        _handler.Replies.Enqueue((200, child));
        _handler.Replies.Enqueue((200, Area));
        _handler.Replies.Enqueue((200, parent));
        _handler.Replies.Enqueue((200, board));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContentIsScopedToTheParentsBoardAndOnlyReturnsRequestedFields(bool withParentField)
    {
        var child = JsonNode.Parse(Child)!.AsObject();
        if (!withParentField)
        {
            child["fields"]!.AsObject().Remove("System.Parent");
            child["relations"] = JsonNode.Parse("""
                [{"rel":"System.LinkTypes.Hierarchy-Reverse","url":"https://dev.azure.com/org/_apis/wit/workItems/9"}]
                """);
        }
        QueueContent(child.ToJsonString());
        var response = await _client.ExecuteAsync(_content, default);
        var result = JsonNode.Parse(response)!;
        Assert.Equal(200, result["status"]!.GetValue<int>());
        Assert.Equal(42, result["body"]!["id"]!.GetValue<int>());
        Assert.Equal(7, result["body"]!["rev"]!.GetValue<int>());
        var fields = result["body"]!["fields"]!.AsObject();
        Assert.Equal(8, fields.Count);
        Assert.Equal(9, fields["System.Parent"]!.GetValue<int>());
        Assert.Equal("Example", fields["System.Title"]!.GetValue<string>());
        Assert.Equal("<p>Original</p>", fields["System.Description"]!.GetValue<string>());
        Assert.Equal("<p>Criteria</p>", fields["Microsoft.VSTS.Common.AcceptanceCriteria"]!.GetValue<string>());
        Assert.DoesNotContain("private", response);
        Assert.DoesNotContain("relations", response);
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
        Assert.EndsWith("/workitems/42?api-version=7.1&$expand=Relations", _handler.Requests[0].Url);
        Assert.EndsWith("/workitems/9?api-version=7.1", _handler.Requests[2].Url);
        Assert.EndsWith("/Team/_apis/work/boards/Team%20Board?api-version=7.1", _handler.Requests[3].Url);
    }

    [Fact]
    public async Task ContentNormalizesMissingOptionalTextWithoutExposingOtherFields()
    {
        var child = JsonNode.Parse(Child)!.AsObject();
        child["fields"]!.AsObject().Remove("System.Description");
        child["fields"]!.AsObject().Remove("Microsoft.VSTS.Common.AcceptanceCriteria");
        QueueContent(child.ToJsonString());
        var result = JsonNode.Parse(await _client.ExecuteAsync(_content, default))!;
        var fields = result["body"]!["fields"]!;
        Assert.Equal("", fields["System.Description"]!.GetValue<string>());
        Assert.Equal("", fields["Microsoft.VSTS.Common.AcceptanceCriteria"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("previewContent", true)]
    [InlineData("updateContent", false)]
    public async Task ContentPatchRequiresTheChildRevisionAndChangesDescriptionOnly(string operation, bool preview)
    {
        QueueContent();
        _handler.Replies.Enqueue((200, """{"id":42,"rev":8,"fields":{"System.Description":"private"}}"""));
        const string html = "<p>Original</p>\n<p>Additional details &amp; links</p>";
        var fields = new JsonObject { ["System.Description"] = html };
        var input = _content with { Operation = operation, Revision = 7, FieldsJson = fields.ToJsonString() };
        var result = JsonNode.Parse(await _client.ExecuteAsync(input, default))!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"status":200,"body":{"id":42,"rev":8}}"""), result));
        var patch = Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Patch);
        Assert.EndsWith("/workitems/42?api-version=7.1" + (preview ? "&validateOnly=true" : ""), patch.Url);
        Assert.Equal("application/json-patch+json", patch.ContentType);
        var operations = JsonNode.Parse(patch.Body!)!.AsArray();
        Assert.Equal(2, operations.Count);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse("""{"op":"test","path":"/rev","value":7}"""), operations[0]));
        Assert.Equal("replace", operations[1]!["op"]!.GetValue<string>());
        Assert.Equal("/fields/System.Description", operations[1]!["path"]!.GetValue<string>());
        Assert.Equal(html, operations[1]!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task RejectsMalformedContentRequestsWithoutNetworkAccess()
    {
        var write = _content with { Operation = "updateContent", Revision = 7, FieldsJson = """{"System.Description":"Details"}""" };
        WorkflowBoardOperation[] invalid =
        [
            _content with { Board = null }, _content with { FieldsJson = "{}" }, write with { Revision = null },
            write with { Revision = 0 }, write with { State = "Closed" }, write with { Html = "Other" },
            write with { FieldsJson = """{"System.Description":"One","System.Description":"Other"}""" },
            write with { FieldsJson = """{"System.Description":"One","System.State":"Closed"}""" },
            write with { FieldsJson = """{"System.Description":"  "}""" },
            write with { FieldsJson = """{"System.Description":42}""" },
            write with { Operation = "previewContent", FieldsJson = """{"Custom.Text":"Details"}""" }
        ];
        foreach (var input in invalid)
            Assert.Contains("invalid_operation", await _client.ExecuteAsync(input, default));
        Assert.Empty(_handler.Requests);
    }

    [Theory]
    [InlineData("stale", "revision_changed")]
    [InlineData("child-project", "wrong_project")]
    [InlineData("parent-project", "wrong_project")]
    [InlineData("child-area", "outside_team")]
    [InlineData("parent-area", "outside_team")]
    [InlineData("parent-missing", "parent_not_confirmed")]
    [InlineData("parent-conflict", "parent_not_confirmed")]
    [InlineData("wrong-board", "outside_board")]
    [InlineData("unmapped", "outside_board")]
    public async Task RejectsUnverifiedChildOrParentBeforeWriting(string failure, string expected)
    {
        var child = JsonNode.Parse(Child)!.AsObject();
        var parent = JsonNode.Parse(Parent)!.AsObject();
        var board = Board;
        switch (failure)
        {
            case "stale": child["rev"] = 8; break;
            case "child-project": child["fields"]!["System.TeamProject"] = "Other"; break;
            case "parent-project": parent["fields"]!["System.TeamProject"] = "Other"; break;
            case "child-area": child["fields"]!["System.AreaPath"] = "Other"; break;
            case "parent-area": parent["fields"]!["System.AreaPath"] = "Other"; break;
            case "parent-missing": child["fields"]!.AsObject().Remove("System.Parent"); break;
            case "parent-conflict":
                child["relations"] = JsonNode.Parse("""
                    [{"rel":"System.LinkTypes.Hierarchy-Reverse","url":"https://dev.azure.com/org/_apis/wit/workItems/4"}]
                    """);
                break;
            case "wrong-board": board = Board.Replace("Team Board", "Other"); break;
            case "unmapped": board = Board.Replace("Change Request", "Other"); break;
        }
        QueueContent(child.ToJsonString(), parent.ToJsonString(), board);
        var input = _content with { Operation = "updateContent", Revision = 7, FieldsJson = """{"System.Description":"Details"}""" };
        Assert.Contains(expected, await _client.ExecuteAsync(input, default));
        Assert.All(_handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Theory]
    [InlineData(100, 8)]
    [InlineData(42, 7)]
    [InlineData(42, 9)]
    public async Task UncertainContentWritesAreNotRepeatedOrEchoed(int id, int rev)
    {
        QueueContent();
        _handler.Replies.Enqueue((200, new JsonObject { ["id"] = id, ["rev"] = rev, ["message"] = "private" }.ToJsonString()));
        var input = _content with { Operation = "updateContent", Revision = 7, FieldsJson = """{"System.Description":"Details"}""" };
        var response = await _client.ExecuteAsync(input, default);
        Assert.Contains("unconfirmed_response", response);
        Assert.DoesNotContain("private", response);
        Assert.Single(_handler.Requests, r => r.Method == HttpMethod.Patch);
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

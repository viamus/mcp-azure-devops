using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Viamus.Azure.Devops.Mcp.Server.Configuration;
using Viamus.Azure.Devops.Mcp.Server.Services;

namespace Viamus.Azure.Devops.Mcp.Server.Tests.Services;

public sealed class WorkflowBoardResponseTests
{
    [Fact]
    public async Task ReconstructsOnlyDistinctRequiredLabelsWhenNoRowsAreAvailable()
    {
        var body = await PreviewAsync("TF401320: rejected 'private' in field Sample Region. Error code: Required. "
            + "field Sample Region. Error code: Required. field Other. Error code: InvalidValue. "
            + "field Opção 2 (PT-BR). Error code: Required. Context: private",
            new JsonObject { ["RuleValidationErrors"] = new JsonArray() });

        Assert.Equal("TF401320: field Sample Region. Error code: Required. field Opção 2 (PT-BR). Error code: Required",
            body["message"]!.GetValue<string>());
        Assert.Empty(body["customProperties"]!["RuleValidationErrors"]!.AsArray());
    }

    [Theory]
    [InlineData("Other: field Sample. Error code: Required")]
    [InlineData("Context TF401320: field Sample. Error code: Required")]
    [InlineData("TF401320: field Sample. Error code: RequiredIf")]
    [InlineData("TF401320: field Sample=private. Error code: Required")]
    [InlineData("TF401320: field Sample\nprivate. Error code: Required")]
    [InlineData("TF401320: field private@example.org. Error code: Required")]
    [InlineData("TF401320: field API Key private. Error code: Required")]
    [InlineData("TF401320: field Password private. Error code: Required")]
    public async Task OmitsMessagesWithoutASafeRequiredLabel(string message)
    {
        var body = await PreviewAsync(message);
        Assert.False(body.ContainsKey("message"));
    }

    [Fact]
    public async Task BoundsProviderInputLabelLengthAndNumberOfErrors()
    {
        var oversized = await PreviewAsync("TF401320: field Sample. Error code: Required. " + new string('x', 16384));
        Assert.False(oversized.ContainsKey("message"));

        var fragments = Enumerable.Range(1, 20).Select(index => $"field Sample {index}. Error code: Required");
        var body = await PreviewAsync($"TF401320: field {new string('x', 129)}. Error code: Required. "
            + string.Join(". ", fragments));
        Assert.Equal("TF401320: " + string.Join(". ", fragments.Take(16)), body["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task StructuredFieldsAndFlagsTakePriorityOverDisplayLabels()
    {
        var details = JsonNode.Parse("""
            {"RuleValidationErrors":[
                {"FieldReferenceName":"Custom.Stage","FieldStatusFlags":"Required, HasValues","InvalidValue":"private"},
                {"fieldReferenceName":"Custom.Priority","fieldStatusFlags":"ReadOnly"}
            ]}
            """)!.AsObject();
        var body = await PreviewAsync("TF401320: field Other. Error code: Required", details);
        Assert.False(body.ContainsKey("message"));
        var rows = body["customProperties"]!["RuleValidationErrors"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.Equal("Custom.Stage", rows[0]!["fieldReferenceName"]!.GetValue<string>());
        Assert.Equal("Required, HasValues", rows[0]!["fieldStatusFlags"]!.GetValue<string>());
        Assert.Equal("ReadOnly", rows[1]!["fieldStatusFlags"]!.GetValue<string>());
    }

    private static async Task<JsonObject> PreviewAsync(string message, JsonObject? details = null)
    {
        var error = new JsonObject
        {
            ["typeKey"] = "RuleValidationException",
            ["message"] = message,
            ["customProperties"] = details
        };
        using var http = new HttpClient(new ValidationHandler(error.ToJsonString()));
        var client = new WorkflowBoardClient(http, Options.Create(new AzureDevOpsOptions
        {
            OrganizationUrl = "https://dev.azure.com/example/",
            PersonalAccessToken = "fixture"
        }));
        var input = new WorkflowBoardOperation("example", "Project", "Team", 42, "previewAssign",
            Board: "Sample", Revision: 7, FieldsJson: """{"System.AssignedTo":"user@example.org"}""");
        var result = await client.ExecuteAsync(input, default);
        Assert.DoesNotContain("private", result);
        var response = JsonNode.Parse(result)!;
        Assert.Equal(400, response["status"]!.GetValue<int>());
        var body = response["body"]!.AsObject();
        Assert.Equal("RuleValidationException", body["typeKey"]!.GetValue<string>());
        return body;
    }

    private sealed class ValidationHandler(string error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string item = """{"id":42,"rev":7,"fields":{"System.TeamProject":"Project","System.AreaPath":"Project","System.WorkItemType":"Task"}}""";
            const string areas = """{"field":{"referenceName":"System.AreaPath"},"values":[{"value":"Project"}]}""";
            if (request.Method == HttpMethod.Get)
            {
                var content = request.RequestUri!.AbsolutePath.EndsWith("/teamfieldvalues", StringComparison.Ordinal)
                    ? areas : item;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(content, System.Text.Encoding.UTF8, "application/json") });
            }
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Contains("validateOnly=true", request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(error, System.Text.Encoding.UTF8, "application/json") });
        }
    }
}

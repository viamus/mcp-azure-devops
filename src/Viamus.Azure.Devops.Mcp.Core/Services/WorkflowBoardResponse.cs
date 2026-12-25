using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Viamus.Azure.Devops.Mcp.Server.Services;

/// <summary>Only pass the fields used for verification and field recovery to the desktop.</summary>
internal static class WorkflowBoardResponse
{
    private static readonly string[] ItemFields =
    [
        "System.TeamProject", "System.AreaPath", "System.State", "System.WorkItemType",
        "Microsoft.VSTS.Common.AcceptanceCriteria"
    ];

    public static JsonObject Select(string operation, JsonObject data)
    {
        if (operation is "assign" or "previewAssign")
            return Pick(data, "id", "rev");

        if (operation is "item" or "move" or "previewMove")
        {
            var result = Pick(data, "id", "rev");
            if (data["fields"] is JsonObject fields)
            {
                var selected = Pick(fields, ItemFields);
                if (fields["System.AssignedTo"] is JsonObject identity)
                    selected["System.AssignedTo"] = Pick(identity, "uniqueName", "mailAddress", "email");
                else if (fields["System.AssignedTo"] is JsonValue direct && direct.TryGetValue<string>(out var email)
                    && System.Net.Mail.MailAddress.TryCreate(email, out var parsed) && parsed.Address == email)
                    selected["System.AssignedTo"] = email;
                foreach (var pair in fields)
                {
                    if (pair.Key.EndsWith("_Kanban.Column", StringComparison.OrdinalIgnoreCase) || pair.Key == "System.BoardColumn"
                        || pair.Key.StartsWith("Custom.", StringComparison.Ordinal) &&
                        !Regex.IsMatch(pair.Key, "credential|password|secret|token|signature", RegexOptions.IgnoreCase))
                        selected[pair.Key] = pair.Value?.DeepClone();
                }
                result["fields"] = selected;
            }
            if (data["relations"] is JsonArray links)
                result["relations"] = new JsonArray(links.OfType<JsonObject>().Select(row => Pick(row, "rel")).ToArray());
            return result;
        }

        if (operation == "update")
        {
            var result = Pick(data, "workItemId", "rev");
            if (data["fields"] is JsonObject fields)
                result["fields"] = Pick(fields, "System.State");
            return result;
        }

        if (operation == "comments" && data["comments"] is JsonArray comments)
        {
            return new JsonObject
            {
                ["comments"] = new JsonArray(comments.OfType<JsonObject>().Select(row => Pick(row, "id", "text")).ToArray())
            };
        }

        return operation switch
        {
            "comment" or "postComment" => Pick(data, "id", "workItemId", "isDeleted", "text"),
            "board" => Board(data),
            "areas" => Pick(data, "field", "values"),
            "field" or "typeField" => Pick(data, "referenceName", "readOnly", "isIdentity", "allowedValues", "type"),
            _ => new JsonObject()
        };
    }

    private static JsonObject Board(JsonObject data)
    {
        var board = Pick(data, "name");
        if (data["fields"]?["columnField"] is JsonObject column)
            board["fields"] = new JsonObject { ["columnField"] = Pick(column, "referenceName") };
        if (data["columns"] is JsonArray columns)
            board["columns"] = new JsonArray(columns.OfType<JsonObject>().Select(c => Pick(c, "name", "stateMappings")).ToArray());
        return board;
    }

    private static JsonObject Pick(JsonObject data, params string[] names)
    {
        var result = new JsonObject();
        foreach (var key in names)
            if (data.TryGetPropertyValue(key, out var value))
                result[key] = value?.DeepClone();
        return result;
    }

    public static JsonObject Validation(JsonObject data)
    {
        if (data["typeKey"]?.GetValue<string>() != "RuleValidationException")
            return new JsonObject();
        var rows = new JsonArray();
        if (data["customProperties"] is JsonObject details)
        {
            var source = details["RuleValidationErrors"] ?? details["ruleValidationErrors"];
            foreach (var row in source is JsonArray list ? list.OfType<JsonObject>() : [details])
            {
                var name = (row["fieldReferenceName"] ?? row["FieldReferenceName"])?.GetValue<string>();
                var flags = (row["fieldStatusFlags"] ?? row["FieldStatusFlags"])?.GetValue<string>();
                if (name != null && Regex.IsMatch(name, @"\A[A-Za-z][A-Za-z0-9_.]{1,127}\z"))
                    rows.Add(new JsonObject
                    {
                        ["fieldReferenceName"] = name,
                        ["fieldStatusFlags"] = flags is not null && Regex.IsMatch(flags, @"\A[a-zA-Z, ]{1,120}\z") ? flags : ""
                    });
            }
        }

        // Some Azure processes return TF401320 with display names only. Reconstruct
        // recognized labels rather than returning the original error text.
        var result = new JsonObject
        {
            ["typeKey"] = "RuleValidationException",
            ["customProperties"] = new JsonObject { ["RuleValidationErrors"] = rows }
        };
        if (rows.Count == 0 && data["message"]?.GetValue<string>() is { } text && text.StartsWith("TF401320:", StringComparison.Ordinal))
        {
            string[] labels = ["Metric Description Standard", "Metric Unit of Measurement Standard", "Target Standard",
                "Metric Official Source Standard", "AI Accelerated Standard", "AI Tool Standard", "Type of AI Assistance Delivery Standard",
                "AI Stage Delivery Standard", "AI Other Tool Standard", "ADR Require Standard", "Link"];
            var errors = labels.Select(label => $"field {label}. Error code: Required").Where(text.Contains);
            result["message"] = "TF401320: " + string.Join(". ", errors);
        }
        return result;
    }
}

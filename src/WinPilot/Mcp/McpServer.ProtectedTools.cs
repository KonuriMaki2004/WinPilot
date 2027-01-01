using System.Text.Json.Nodes;

namespace WinPilot.Mcp;

public sealed partial class McpServer
{
    // Keep the discoverable contract and the accepted keys in one place. A
    // misspelled window or an absent text must not become an implicit edit.
    private static readonly JsonObject ProtectedTools = BuildProtectedTools();

    private static JsonObject BuildProtectedTools()
    {
        static JsonObject Choice(string description, params string[] choices)
        {
            var obj = Prop("string", description);
            obj["enum"] = new JsonArray(choices.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray());
            return obj;
        }
        static JsonObject Schema(JsonObject fields, params string[] required) => new()
        {
            ["type"] = "object", ["additionalProperties"] = false, ["properties"] = fields,
            ["required"] = new JsonArray(required.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray())
        };
        static JsonObject Window() => Prop("string", "Optional exact bound HWND. Omit to use the bound window.");
        static JsonObject Snapshot() => Prop("string", "Recent snapshotId from this session.");
        static JsonObject EditFields() => new()
        {
            ["text"] = Prop("string", "Literal content. No Enter or clipboard."),
            ["textMode"] = Choice("Explicit write mode. Omit only with clearFirst=true.", "replace", "append"),
            ["clearFirst"] = Prop("boolean", "true means replace. Incompatible with append.")
        };
        static JsonObject WaitFields() => new()
        {
            ["waitForText"] = Prop("string", "Optional substring. Omit for window image stability."),
            ["timeoutMs"] = Prop("integer", "Wait budget in milliseconds.")
        };
        static JsonObject WriteFields() => new()
        {
            ["refId"] = Prop("string", "UIA ref from the specified snapshot."),
            ["verify"] = Choice("Edit readback is mandatory. Supply expect for Invoke verification.", "auto", "l1"),
            ["expect"] = Schema(new JsonObject
            {
                ["kind"] = Choice("Value predicates apply only to Edit.", "value_equals", "value_contains",
                    "text_appears", "window_title_contains"),
                ["text"] = Prop("string", "Expected UI text, title substring or value."),
                ["equals"] = Prop("string", "Edit value in place of text."),
                ["timeoutMs"] = Prop("integer", "Assertion timeout in milliseconds.")
            }, "kind")
        };
        static JsonObject Join(params JsonObject[] parts)
        {
            var result = new JsonObject();
            foreach (var part in parts)
                foreach (var pair in part) result.Add(pair.Key, pair.Value!.DeepClone());
            return result;
        }
        static JsonObject Binding() => new()
        {
            ["window"] = Window(), ["snapshotId"] = Snapshot(),
            ["mode"] = Choice("Optional. This session cannot use foreground actions.", "background")
        };
        var steps = Schema(Join(new JsonObject
        {
            ["action"] = Choice("type needs refId, text and a write mode. click needs refId.", "type", "click", "wait"),
            ["delayAfterMs"] = Prop("integer", "Delay after delivery within the 3 s grant.")
        }, WriteFields(), EditFields(), WaitFields()), "action");
        var tools = new JsonArray
        {
            ToolDef("winpilot_list_windows", "Read only the bound window.", Schema(new JsonObject())),
            ToolDef("winpilot_snapshot", "Observe only the bound window. Prefer includeScreenshot=false and includeOcr=never.",
                Schema(new JsonObject
                {
                    ["window"] = Window(),
                    ["captureMethod"] = Choice("Window-scoped capture only.", "auto", "printwindow", "wgc"),
                    ["includeUia"] = Prop("boolean", "Inspect UIA controls."),
                    ["includeOcr"] = Choice("Window image OCR policy.", "never", "auto", "always"),
                    ["includeScreenshot"] = Prop("boolean", "Return a window image."),
                    ["annotate"] = Prop("boolean", "Show control references."),
                    ["showGrid"] = Prop("boolean", "Show the ruler."),
                    ["maxEdge"] = Prop("integer", "Image size limit."),
                    ["maxElements"] = Prop("integer", "UIA element limit."),
                    ["query"] = Prop("string", "Control filter."),
                    ["sourceSnapshotId"] = Snapshot(),
                    ["cropX"] = Prop("integer", "Window crop left."),
                    ["cropY"] = Prop("integer", "Window crop top."),
                    ["cropWidth"] = Prop("integer", "Crop width."),
                    ["cropHeight"] = Prop("integer", "Crop height."),
                    ["freshness"] = Choice("WGC frame policy.", "latest", "fresh", "after_action"),
                    ["freshnessTimeoutMs"] = Prop("integer", "Fresh frame wait in milliseconds.")
                })),
            ToolDef("winpilot_type", "Set an approved Edit by UIA. Use textMode=replace or append.",
                Schema(Join(Binding(), WriteFields(), EditFields()), "snapshotId", "refId", "text")),
            ToolDef("winpilot_click", "Invoke an approved Button. Without expect, observe again before another write.",
                Schema(Join(Binding(), WriteFields()), "snapshotId", "refId")),
            ToolDef("winpilot_batch", "One bound window. An Invoke without expect must be the last write.",
                Schema(Join(Binding(), new JsonObject
                {
                    ["steps"] = new JsonObject { ["type"] = "array", ["items"] = steps },
                    ["snapshotAfter"] = Prop("boolean", "Read the bound window after delivery.")
                }), "snapshotId", "steps")),
            ToolDef("winpilot_wait", "Wait in the bound window.",
                Schema(Join(WaitFields(), new JsonObject { ["window"] = Window(), ["snapshotId"] = Snapshot() }))),
            ToolDef("winpilot_hud", "Read the protection status, pause or stop.",
                Schema(new JsonObject { ["command"] = Choice("HUD command.", "status", "pause", "stop") }, "command"))
        };
        return new JsonObject { ["tools"] = tools };
    }

    private static string? ProtectedArgumentError(string name, JsonObject args)
    {
        if (name == "winpilot_batch" && args["steps"] is JsonArray steps)
        {
            foreach (var node in steps)
            {
                if (node is not JsonObject step) return "protected_background";
                if (step.Any(kv => kv.Key is "window" or "target" or "snapshotId" or "targetHwndHex"))
                    return "target_conflict";
                if (step["action"]?.ToString() == "wait")
                {
                    if (step.Any(kv => kv.Key is not ("action" or "delayAfterMs" or "waitForText" or "timeoutMs")))
                        return "protected_background";
                }
                else if (step.ContainsKey("waitForText") || step.ContainsKey("timeoutMs")) return "protected_background";
            }
        }
        var tool = ProtectedTools["tools"]!.AsArray().FirstOrDefault(t => t!["name"]!.GetValue<string>() == name);
        return tool != null && Matches(args, tool["inputSchema"]!) ? null : "protected_background";
    }

    // Only the small set of JSON types used by the contract above. Keep
    // operation semantics and permission checks in PilotSession as well.
    private static bool Matches(JsonNode? value, JsonNode schema) => schema["type"]!.GetValue<string>() switch
    {
        "object" => value is JsonObject obj &&
            schema["required"]!.AsArray().All(k => obj.ContainsKey(k!.GetValue<string>())) &&
            obj.All(p => schema["properties"]![p.Key] is { } field && Matches(p.Value, field)),
        "array" => value is JsonArray arr && arr.All(item => Matches(item, schema["items"]!)),
        "integer" => value is JsonValue i && i.TryGetValue<int>(out _),
        "boolean" => value is JsonValue b && b.TryGetValue<bool>(out _),
        "string" => value is JsonValue s && s.TryGetValue<string>(out string? text) &&
            (schema["enum"] is not JsonArray values || values.Any(v => v!.GetValue<string>() == text)),
        _ => false
    };
}

using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// Antigravity integration: installs a PreToolUse hook ("phonebox-approvals") in ~/.gemini/config/hooks.json
/// that posts Antigravity tool calls (run_command, write_file, edit_file, call_mcp_tool, read_url_content, search_web)
/// to this agent, displays Allow / Deny on the paired phone, and returns Antigravity's PreToolUse decision JSON on stdout.
/// Fails open on any error, timeout, unknown input shape, missing phone, or disabled switch by printing nothing so
/// Antigravity falls back to its own permission UI. Never answers "allow" on its own.
/// </summary>
public static class AntigravityHook
{
    public const string Endpoint = "/api/hooks/antigravity/permission";
    public const string HookKey = "phonebox-approvals";
    public const string DefaultMatcher = "run_command|write_file|edit_file|call_mcp_tool|read_url_content|search_web";

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static readonly string HooksPath = Path.Combine(Home, ".gemini", "config", "hooks.json");

    /// <summary>Handles one PreToolUse hook call; returns Antigravity decision JSON or null for "no decision" (fail open).</summary>
    public static async Task<object?> HandleAsync(JsonElement input, ConfigStore cfg, ApprovalStore approvals,
        SessionMonitor sessions, CancellationToken aborted)
    {
        try
        {
            if (!cfg.Get().Antigravity.PhoneApprovals || ToPermissionRequest(input) is not { } request) return null;
            var decision = await ClaudeHook.DecideAsync(request, cfg, approvals, sessions, aborted, "Antigravity", "antigravity:", allowQuestions: false);
            return Output(decision);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Antigravity PreToolUse stdout JSON for a phone decision.
    /// Only explicit "allow" or "deny" from the phone produces output; anything else returns null (fail open).
    /// No "Always allow" in this first integration.
    /// </summary>
    internal static object? Output(string? decision) => decision switch
    {
        "allow" => new
        {
            decision = "allow",
            reason = "Allowed from the PhoneBox panel.",
        },
        "deny" => new
        {
            decision = "deny",
            reason = "Denied from the PhoneBox panel.",
        },
        _ => null,
    };

    /// <summary>
    /// Translates an Antigravity PreToolUse stdin payload (camelCase) into PhoneBox's PermissionRequest shape.
    /// Only extracts workspace folder, conversation id, tool name, and command/file path/URL/tool arguments.
    /// Never reads or forwards user prompt text (lastUserInput) or transcript paths.
    /// Returns null for any non-PreToolUse or unknown/incomplete payload so the hook fails open.
    /// </summary>
    internal static JsonElement? ToPermissionRequest(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        if (Str(input, "hookEventName") is { Length: > 0 } ev && !string.Equals(ev, "PreToolUse", StringComparison.Ordinal))
            return null;
        if (!input.TryGetProperty("toolCall", out var tc) || tc.ValueKind != JsonValueKind.Object) return null;
        var rawName = Str(tc, "name");
        if (string.IsNullOrWhiteSpace(rawName)) return null;

        var cwd = Str(input, "cwd") is { Length: > 0 } c ? c
            : input.TryGetProperty("workspacePaths", out var roots) && roots.ValueKind == JsonValueKind.Array
              && roots.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.String } first ? first.GetString() ?? "" : "";

        var hasArgs = tc.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object;
        var argsObj = hasArgs ? JsonNode.Parse(a.GetRawText()) as JsonObject ?? [] : [];

        string toolName;
        JsonObject toolInput;
        switch (rawName)
        {
            case "run_command":
                var cmd = hasArgs ? Str(a, "CommandLine") ?? Str(a, "command") : null;
                if (string.IsNullOrWhiteSpace(cmd)) return null;
                toolName = "Bash";
                toolInput = new JsonObject { ["command"] = cmd };
                if (hasArgs && Str(a, "toolSummary") is { Length: > 0 } sum) toolInput["description"] = sum;
                break;
            case "write_file":
                var writePath = hasArgs ? Str(a, "Path") ?? Str(a, "path") ?? Str(a, "TargetFile") : null;
                if (string.IsNullOrWhiteSpace(writePath)) return null;
                toolName = "Write";
                toolInput = new JsonObject { ["file_path"] = writePath };
                break;
            case "edit_file":
                var editPath = hasArgs ? Str(a, "Path") ?? Str(a, "path") ?? Str(a, "TargetFile") : null;
                if (string.IsNullOrWhiteSpace(editPath)) return null;
                toolName = "Edit";
                toolInput = new JsonObject { ["file_path"] = editPath };
                break;
            case "read_url_content":
                var url = hasArgs ? Str(a, "Url") ?? Str(a, "url") : null;
                if (string.IsNullOrWhiteSpace(url)) return null;
                toolName = "WebFetch";
                toolInput = new JsonObject { ["url"] = url };
                break;
            case "search_web":
                var query = hasArgs ? Str(a, "query") ?? Str(a, "Query") : null;
                if (string.IsNullOrWhiteSpace(query)) return null;
                toolName = "WebSearch";
                toolInput = new JsonObject { ["query"] = query };
                break;
            case "call_mcp_tool":
                var server = (hasArgs ? Str(a, "ServerName") : null) ?? "mcp";
                var tool = (hasArgs ? Str(a, "ToolName") : null) ?? "tool";
                toolName = $"mcp__{server}__{tool}";
                toolInput = argsObj;
                break;
            default:
                toolName = rawName;
                toolInput = argsObj;
                break;
        }

        var request = new JsonObject
        {
            ["cwd"] = cwd,
            ["session_id"] = Str(input, "conversationId") ?? "",
            ["tool_name"] = toolName,
            ["tool_input"] = toolInput,
        };
        return JsonSerializer.SerializeToElement(request);
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// Hook shell command. Antigravity runs commands via cmd /c on Windows and sh -c on Unix.
    /// Posts stdin JSON to PhoneBox and writes the JSON decision to stdout (or prints nothing on error/no decision).
    /// </summary>
    internal static string HookCommand(int port, bool windows) => windows
        ? "powershell -NoProfile -NonInteractive -Command \"" +
          "$ProgressPreference='SilentlyContinue'; try { " +
          "$b = (New-Object IO.StreamReader([Console]::OpenStandardInput(), (New-Object Text.UTF8Encoding $false))).ReadToEnd(); " +
          "$r = Invoke-WebRequest -UseBasicParsing -Method Post " +
          $"-Uri 'http://127.0.0.1:{port}{Endpoint}' -ContentType 'application/json; charset=utf-8' " +
          "-Body ([Text.Encoding]::UTF8.GetBytes($b)) -TimeoutSec 3600; " +
          "if ($r.Content) { [Console]::Out.Write($r.Content) } } catch { }; exit 0\""
        : $"curl -s --noproxy 127.0.0.1 --max-time 3600 -X POST http://127.0.0.1:{port}{Endpoint} -H \"Content-Type: application/json\" --data-binary \"@-\" || true";

    public static bool Installed() => Installed(HooksPath);

    internal static bool Installed(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            return root is not null && root.ContainsKey(HookKey);
        }
        catch { return false; }
    }

    public static string? Configure(bool install, int port, int timeoutSec, string? matcher = null) =>
        Configure(install, port, timeoutSec, matcher, HooksPath, OperatingSystem.IsWindows());

    internal static string? Configure(bool install, int port, int timeoutSec, string? matcher, string path, bool windows)
    {
        try
        {
            JsonObject root;
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path);
                root = string.IsNullOrWhiteSpace(raw) ? [] : (JsonNode.Parse(raw) as JsonObject
                    ?? throw new InvalidDataException("hooks.json must contain a JSON object"));
                File.Copy(path, path + ".phonebox.bak", overwrite: true);
            }
            else
            {
                if (!install) return null;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                root = [];
            }

            if (install)
            {
                var cleanMatcher = string.IsNullOrWhiteSpace(matcher) ? DefaultMatcher : matcher.Trim();
                var sec = Math.Clamp(timeoutSec + 15, 30, 3600);
                root[HookKey] = new JsonObject
                {
                    ["enabled"] = true,
                    ["PreToolUse"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["matcher"] = cleanMatcher,
                            ["hooks"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "command",
                                    ["command"] = HookCommand(port, windows),
                                    ["timeout"] = sec,
                                },
                            },
                        },
                    },
                };
            }
            else
            {
                root.Remove(HookKey);
            }

            var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            var tmp = path + $".{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}

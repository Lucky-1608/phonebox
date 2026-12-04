using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class AntigravityHookTests
{
    /// <summary>
    /// Sanitized Antigravity PreToolUse stdin fixture matching Google's hooks.json camelCase contract,
    /// including lastUserInput and transcriptPath to verify prompt/chat text is never forwarded to the phone.
    /// </summary>
    private const string CapturedRunCommandFixture = """
        {
          "conversationId": "ec33ebf9-0cba-4100-8142-c61503f6c587",
          "workspacePaths": ["/workspace/demo-app"],
          "transcriptPath": "/home/user/.gemini/antigravity/brain/ec33ebf9/transcript.jsonl",
          "artifactDirectoryPath": "/home/user/.gemini/antigravity/brain/ec33ebf9",
          "modelName": "auto",
          "lastUserInput": "PRIVATE PROMPT TEXT THAT MUST NEVER REACH THE PHONE",
          "hookEventName": "PreToolUse",
          "cwd": "/workspace/demo-app",
          "stepIdx": 19,
          "toolCall": {
            "id": "toolu_01",
            "name": "run_command",
            "args": {
              "CommandLine": "npm test",
              "toolSummary": "Run unit tests"
            }
          }
        }
        """;

    [Fact]
    public void CapturedFixture_ExtractsCardFieldsWithoutPromptOrTranscript()
    {
        var input = JsonSerializer.Deserialize<JsonElement>(CapturedRunCommandFixture);
        var req = AntigravityHook.ToPermissionRequest(input);
        Assert.NotNull(req);

        var raw = req!.Value.GetRawText();
        Assert.Equal("Bash", req.Value.GetProperty("tool_name").GetString());
        Assert.Equal("npm test", req.Value.GetProperty("tool_input").GetProperty("command").GetString());
        Assert.Equal("Run unit tests", req.Value.GetProperty("tool_input").GetProperty("description").GetString());
        Assert.Equal("/workspace/demo-app", req.Value.GetProperty("cwd").GetString());
        Assert.Equal("ec33ebf9-0cba-4100-8142-c61503f6c587", req.Value.GetProperty("session_id").GetString());

        // No user prompt text or transcript path ever reaches the approval card
        Assert.DoesNotContain("PRIVATE PROMPT TEXT", raw);
        Assert.DoesNotContain("transcript.jsonl", raw);
    }

    [Fact]
    public void ToPermissionRequest_MapsFileEditWriteMcpAndUrlTools()
    {
        var write = JsonSerializer.Deserialize<JsonElement>("""
            {"conversationId":"c1","cwd":"/repo","hookEventName":"PreToolUse","toolCall":{"id":"t1","name":"write_file","args":{"Path":"/repo/a.txt","Content":"secret"}}}
            """);
        var wReq = AntigravityHook.ToPermissionRequest(write);
        Assert.NotNull(wReq);
        Assert.Equal("Write", wReq!.Value.GetProperty("tool_name").GetString());
        Assert.Equal("/repo/a.txt", wReq.Value.GetProperty("tool_input").GetProperty("file_path").GetString());
        Assert.DoesNotContain("secret", wReq.Value.GetRawText());

        var fetch = JsonSerializer.Deserialize<JsonElement>("""
            {"conversationId":"c2","workspacePaths":["/repo"],"hookEventName":"PreToolUse","toolCall":{"id":"t2","name":"read_url_content","args":{"Url":"https://example.com"}}}
            """);
        var fReq = AntigravityHook.ToPermissionRequest(fetch);
        Assert.NotNull(fReq);
        Assert.Equal("WebFetch", fReq!.Value.GetProperty("tool_name").GetString());
        Assert.Equal("https://example.com", fReq.Value.GetProperty("tool_input").GetProperty("url").GetString());

        var mcp = JsonSerializer.Deserialize<JsonElement>("""
            {"conversationId":"c3","workspacePaths":["/repo"],"hookEventName":"PreToolUse","toolCall":{"id":"t3","name":"call_mcp_tool","args":{"ServerName":"firebase","ToolName":"deploy"}}}
            """);
        var mReq = AntigravityHook.ToPermissionRequest(mcp);
        Assert.NotNull(mReq);
        Assert.Equal("mcp__firebase__deploy", mReq!.Value.GetProperty("tool_name").GetString());
    }

    [Fact]
    public void FailOpen_UnknownOrNonPreToolUseInputReturnsNull()
    {
        // Wrong hook event
        var postTool = JsonSerializer.Deserialize<JsonElement>("""
            {"hookEventName":"PostToolUse","toolCall":{"name":"run_command","args":{"CommandLine":"ls"}}}
            """);
        Assert.Null(AntigravityHook.ToPermissionRequest(postTool));

        // Missing toolCall
        var empty = JsonSerializer.Deserialize<JsonElement>("{}");
        Assert.Null(AntigravityHook.ToPermissionRequest(empty));

        // Missing required command argument for run_command
        var missingCmd = JsonSerializer.Deserialize<JsonElement>("""
            {"hookEventName":"PreToolUse","toolCall":{"name":"run_command","args":{}}}
            """);
        Assert.Null(AntigravityHook.ToPermissionRequest(missingCmd));

        // Output never allows on null, unknown, or unsupported "always"
        Assert.NotNull(AntigravityHook.Output("allow"));
        Assert.NotNull(AntigravityHook.Output("deny"));
        Assert.Null(AntigravityHook.Output(null));
        Assert.Null(AntigravityHook.Output("always"));
        Assert.Null(AntigravityHook.Output("unexpected"));
    }

    [Fact]
    public async Task FailOpen_SwitchOffAndNoPhoneConnectedReturnNull()
    {
        var cfgPath = Path.Combine(Path.GetTempPath(), $"phonebox-agy-cfg-{Guid.NewGuid():N}.json");
        try
        {
            var cfg = new ConfigStore(cfgPath);
            var push = new PushStore();
            var approvals = new ApprovalStore(push, NullLogger<ApprovalStore>.Instance);
            var sessions = new SessionMonitor(cfg, NullLogger<SessionMonitor>.Instance);
            var input = JsonSerializer.Deserialize<JsonElement>(CapturedRunCommandFixture);

            // 1. Default off (antigravity.phoneApprovals == false) -> null
            Assert.False(cfg.Get().Antigravity.PhoneApprovals);
            var offResult = await AntigravityHook.HandleAsync(input, cfg, approvals, sessions, CancellationToken.None);
            Assert.Null(offResult);

            // 2. Enabled, but no phone connected -> null
            var updated = cfg.Get();
            updated.Antigravity.PhoneApprovals = true;
            cfg.Save(updated);
            Interlocked.Exchange(ref ApprovalStore.PhoneLastSeen, 0);
            var noPhoneResult = await AntigravityHook.HandleAsync(input, cfg, approvals, sessions, CancellationToken.None);
            Assert.Null(noPhoneResult);
        }
        finally
        {
            try { File.Delete(cfgPath); } catch { }
        }
    }

    [Fact]
    public void Configure_MergesBacksUpRemovesAndRefusesBrokenJson()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"phonebox-agy-hook-{Guid.NewGuid():N}.json");
        var bak = tmp + ".phonebox.bak";
        try
        {
            // Existing file with another hook
            const string original = """{"existing-hook":{"enabled":true}}""";
            File.WriteAllText(tmp, original);

            Assert.Null(AntigravityHook.Configure(true, 8765, 90, null, tmp, windows: true));
            Assert.True(AntigravityHook.Installed(tmp));
            Assert.True(File.Exists(bak));
            Assert.Equal(original, File.ReadAllText(bak));

            var merged = File.ReadAllText(tmp);
            Assert.Contains("existing-hook", merged);
            Assert.Contains("phonebox-approvals", merged);
            Assert.Contains("/api/hooks/antigravity/permission", merged);
            Assert.Contains("read_url_content", merged);

            // Remove leaves existing-hook intact
            Assert.Null(AntigravityHook.Configure(false, 8765, 90, null, tmp, windows: true));
            Assert.False(AntigravityHook.Installed(tmp));
            Assert.Contains("existing-hook", File.ReadAllText(tmp));

            // Broken JSON file returns an error and does not overwrite the file
            const string broken = "{ not valid json";
            File.WriteAllText(tmp, broken);
            var err = AntigravityHook.Configure(true, 8765, 90, null, tmp, windows: true);
            Assert.NotNull(err);
            Assert.Equal(broken, File.ReadAllText(tmp));
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { File.Delete(bak); } catch { }
        }
    }
}

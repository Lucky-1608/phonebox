using System.Text.Json;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class AntigravityHookTests
{
    [Fact]
    public void ToPermissionRequest_MapsRunCommandAndMcpAndWrite()
    {
        var cmd = JsonSerializer.Deserialize<JsonElement>("""
            {
              "conversationId": "conv-123",
              "cwd": "C:\\work\\app",
              "hookEventName": "PreToolUse",
              "toolCall": {
                "id": "toolu_1",
                "name": "run_command",
                "args": { "CommandLine": "npm test", "toolSummary": "Run tests" }
              }
            }
            """);
        var req = AntigravityHook.ToPermissionRequest(cmd);
        Assert.NotNull(req);
        Assert.Equal("Bash", req!.Value.GetProperty("tool_name").GetString());
        Assert.Equal("npm test", req.Value.GetProperty("tool_input").GetProperty("command").GetString());
        Assert.Equal("conv-123", req.Value.GetProperty("session_id").GetString());

        var mcp = JsonSerializer.Deserialize<JsonElement>("""
            {
              "conversationId": "conv-456",
              "workspacePaths": ["/repo"],
              "hookEventName": "PreToolUse",
              "toolCall": {
                "id": "toolu_2",
                "name": "call_mcp_tool",
                "args": { "ServerName": "firebase", "ToolName": "deploy" }
              }
            }
            """);
        var mcpReq = AntigravityHook.ToPermissionRequest(mcp);
        Assert.NotNull(mcpReq);
        Assert.Equal("mcp__firebase__deploy", mcpReq!.Value.GetProperty("tool_name").GetString());
        Assert.Equal("/repo", mcpReq.Value.GetProperty("cwd").GetString());
    }

    [Fact]
    public void Output_MapsDecisionsAndReturnsNullForNoDecision()
    {
        Assert.NotNull(AntigravityHook.Output("allow"));
        Assert.NotNull(AntigravityHook.Output("always"));
        Assert.NotNull(AntigravityHook.Output("deny"));
        Assert.Null(AntigravityHook.Output(null));
    }

    [Fact]
    public void Configure_InstallsAndRemovesWithoutTouchingOtherHooks()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"phonebox-agy-hook-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tmp, """{"existing-hook":{"enabled":true}}""");
            Assert.Null(AntigravityHook.Configure(true, 8765, 90, null, tmp, windows: true));
            Assert.True(AntigravityHook.Installed(tmp));
            var json = File.ReadAllText(tmp);
            Assert.Contains("existing-hook", json);
            Assert.Contains("phonebox-approvals", json);
            Assert.Contains("/api/hooks/antigravity/permission", json);

            Assert.Null(AntigravityHook.Configure(false, 8765, 90, null, tmp, windows: true));
            Assert.False(AntigravityHook.Installed(tmp));
            Assert.Contains("existing-hook", File.ReadAllText(tmp));
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
            try { File.Delete(tmp + ".phonebox.bak"); } catch { }
        }
    }
}

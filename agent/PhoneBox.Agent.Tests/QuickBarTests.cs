using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PhoneBox.Agent.Tests;

public class QuickBarTests
{
    [Fact]
    public void AllowedOverLan_IncludesNewQuickBarEndpoints()
    {
        Assert.True(Lan.AllowedOverLan(new PathString("/api/apps/running")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/apps/action")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/capture/status")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/capture/screenshot")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/capture/record/start")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/capture/record/stop")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/signature/save")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/signature/insert")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/clipboard/history")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/controls/hdr")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/transfers/info")));
        Assert.True(Lan.AllowedOverLan(new PathString("/api/transfers/abc12345/def12345/content")));
    }

    [Fact]
    public void ToPublic_StripsLocalCaptureAndTransferFolders()
    {
        var cfg = new AgentConfig
        {
            QuickBar = new QuickBarConfig
            {
                Enabled = true,
                CaptureFolder = @"C:\Secret\Captures",
                TransferFolder = @"C:\Secret\Transfers",
                PerformanceMode = "on",
            },
        };
        var json = JsonSerializer.Serialize(cfg.ToPublic());
        Assert.Contains("quickBar", json);
        Assert.Contains("\"PerformanceMode\":\"on\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Secret", json);
    }

    [Fact]
    public void AppCatalog_WindowsId_DistinguishesArgumentsAndValidatesAumid()
    {
        var a = AppCatalog.WindowsAppId(@"C:\Program Files\App\app.exe", null);
        var b = AppCatalog.WindowsAppId(@"C:\Program Files\App\app.exe", "--profile=work");
        var c = AppCatalog.WindowsAppId(@"c:/program files/app/app.exe", "--profile=work");
        Assert.NotEqual(a, b);
        Assert.Equal(b, c);

        Assert.True(AppCatalog.IsValidAumid("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"));
        Assert.False(AppCatalog.IsValidAumid("not-a-valid-aumid"));
        Assert.False(AppCatalog.IsValidAumid("bad path\\calc.exe!App"));
    }

    [Fact]
    public void SignatureService_ValidatesInkAndStrokeBounds()
    {
        Assert.NotNull(SignatureService.Validate(null));
        Assert.NotNull(SignatureService.Validate(new SignatureRequest("red", [[[0.1, 0.2]]])));
        Assert.NotNull(SignatureService.Validate(new SignatureRequest("black", [])));
        Assert.NotNull(SignatureService.Validate(new SignatureRequest("black", [[[1.5, 0.2]]])));
        Assert.Null(SignatureService.Validate(new SignatureRequest("blue", [[[0.1, 0.2], [0.5, 0.6]]])));
    }

    [Fact]
    public void FileTransferService_SanitizesReservedAndBidiFilenames()
    {
        Assert.Equal("_CON.txt", FileTransferService.SanitizeFileName("CON.txt"));
        Assert.Equal("_NUL", FileTransferService.SanitizeFileName("NUL"));
        Assert.Equal("photo.png", FileTransferService.SanitizeFileName("..\\..\\photo.png"));
        Assert.Equal("safe.txt", FileTransferService.SanitizeFileName("sa\u202Efe.txt"));
        Assert.Equal("file", FileTransferService.SanitizeFileName("   ...  "));
    }

    [Fact]
    public void TrackpadHandler_ZoomAndQuickBarPermissionWork()
    {
        var calls = new List<KeySender.MouseCall>();
        KeySender.TestMouseSink = calls.Add;
        try
        {
            TrackpadHandler.Execute(new TrackpadPayload("zoom", null, null, null, null, Steps: 3));
            Assert.Single(calls);
            Assert.Equal("zoom", calls[0].Kind);
            Assert.Equal(3, calls[0].Delta);

            var cfg = new AgentConfig { QuickBar = new QuickBarConfig { Enabled = true, AllowInput = true } };
            Assert.True(TrackpadHandler.IsAllowed(cfg));
            cfg.QuickBar.AllowInput = false;
            Assert.False(TrackpadHandler.IsAllowed(cfg));
        }
        finally
        {
            KeySender.TestMouseSink = null;
        }
    }

    [Fact]
    public void AntigravityHook_TranslatesPreToolUseAndConfiguresHooksJson()
    {
        var input = JsonSerializer.Deserialize<JsonElement>("""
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
        var req = AntigravityHook.ToPermissionRequest(input);
        Assert.NotNull(req);
        Assert.Equal("Bash", req!.Value.GetProperty("tool_name").GetString());
        Assert.Equal("npm test", req.Value.GetProperty("tool_input").GetProperty("command").GetString());
        Assert.Equal("conv-123", req.Value.GetProperty("session_id").GetString());

        Assert.NotNull(AntigravityHook.Output("allow"));
        Assert.NotNull(AntigravityHook.Output("deny"));
        Assert.Null(AntigravityHook.Output(null));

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

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Xunit;

namespace AudioNovelify.Gateway.Tests;

public sealed class LlmGatewayTests
{
    private sealed class StubCompletionClient(string response) : ILlmCompletionClient
    {
        public string? LastSystemPrompt { get; private set; }
        public string? LastUserPrompt { get; private set; }

        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            double temperature = 0.7,
            CancellationToken ct = default)
        {
            LastSystemPrompt = systemPrompt;
            LastUserPrompt = userPrompt;
            return Task.FromResult(response);
        }
    }

    [Fact]
    public void LlmProviderSettings_parses_keys_and_formats_metadata()
    {
        Assert.Equal(LlmProviderKind.CodexCli, LlmProviderSettings.ParseProvider("codex"));
        Assert.Equal(LlmProviderKind.CodexCli, LlmProviderSettings.ParseProvider(" CodexCli "));
        Assert.Equal(LlmProviderKind.OpenCodeCli, LlmProviderSettings.ParseProvider("opencode"));
        Assert.Equal(LlmProviderKind.AntigravityCli, LlmProviderSettings.ParseProvider("agy"));
        Assert.Equal(LlmProviderKind.AntigravityCli, LlmProviderSettings.ParseProvider("antigravity"));
        Assert.Equal(LlmProviderKind.OpenAiCompatible, LlmProviderSettings.ParseProvider("unknown"));

        Assert.Equal("codex", LlmProviderSettings.ToConfigKey(LlmProviderKind.CodexCli));
        Assert.Equal("opencode", LlmProviderSettings.ToConfigKey(LlmProviderKind.OpenCodeCli));
        Assert.Equal("antigravity", LlmProviderSettings.ToConfigKey(LlmProviderKind.AntigravityCli));
        Assert.Equal("openai", LlmProviderSettings.ToConfigKey(LlmProviderKind.OpenAiCompatible));

        Assert.True(LlmProviderSettings.IsCliProvider(LlmProviderKind.CodexCli));
        Assert.False(LlmProviderSettings.IsCliProvider(LlmProviderKind.OpenAiCompatible));
        Assert.Contains("gpt-5.3-codex", LlmProviderSettings.DefaultModelPlaceholder(LlmProviderKind.CodexCli));
    }

    [Fact]
    public void LlmJsonHelper_extracts_json_from_fenced_and_prose_responses()
    {
        var fencedArray = "Here is your output:\n```json\n[{\"speaker\":\"ELENA\"}]\n```\nDone.";
        Assert.Equal("[{\"speaker\":\"ELENA\"}]", LlmJsonHelper.ExtractJsonArray(fencedArray));

        var fencedObject = "```json\n{\"description\":\"Warm narrator\",\"sample\":\"Hello\"}\n```";
        Assert.Equal("{\"description\":\"Warm narrator\",\"sample\":\"Hello\"}", LlmJsonHelper.ExtractJsonObject(fencedObject));

        Assert.Equal("[]", LlmJsonHelper.ExtractJsonArray(""));
        Assert.Equal("{}", LlmJsonHelper.ExtractJsonObject("   "));
    }

    [Fact]
    public void LlmJsonHelper_extracts_balanced_json_when_prose_contains_brackets()
    {
        // Trailing commentary contains a stray ']' and the payload contains a
        // bracket inside a string; first-to-last bracket slicing would corrupt it.
        var payload = "[{\"speaker\":\"ELENA\",\"text\":\"see [1] and more\"}]";
        var raw = "Sure! Output below.\n" + payload + "\nHope that helps (probably [let me know]).";
        var extracted = LlmJsonHelper.ExtractJsonArray(raw);
        Assert.Equal(payload, extracted);
        using var doc = JsonDocument.Parse(extracted);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);

        var objPayload = "{\"description\":\"a } b\",\"sample\":\"x\"}";
        var objRaw = "Answer below.\n" + objPayload + "\ndone";
        var obj = LlmJsonHelper.ExtractJsonObject(objRaw);
        Assert.Equal(objPayload, obj);
        using var objDoc = JsonDocument.Parse(obj);
        Assert.Equal("a } b", objDoc.RootElement.GetProperty("description").GetString());
    }

    [Fact]
    public void LlmJsonHelper_parses_opencode_jsonl_text_and_errors()
    {
        var jsonl = """
            {"type":"step_start","part":{"type":"step-start"}}
            {"type":"text","part":{"type":"text","text":"[{\"speaker\":\"NARRATOR\","}}
            {"type":"text","part":{"type":"text","text":"\"text\":\"Hello\"}]"}}
            """;
        var text = LlmJsonHelper.ParseOpenCodeJsonlOutput(jsonl, "");
        Assert.Equal("[{\"speaker\":\"NARRATOR\",\"text\":\"Hello\"}]", text);

        var errJsonl = """
            {"type":"step_start","part":{"type":"step-start"}}
            {"type":"error","error":{"type":"provider.auth","message":"Subscription ended"}}
            """;
        var ex = Assert.Throws<InvalidOperationException>(() => LlmJsonHelper.ParseOpenCodeJsonlOutput(errJsonl, ""));
        Assert.Contains("Subscription ended", ex.Message);
    }

    [Fact]
    public void LlmJsonHelper_parses_antigravity_envelopes_and_plain_fallback()
    {
        Assert.Equal(
            "[{\"id\":0}]",
            LlmJsonHelper.ParseAntigravityJsonOutput("""{"response":"[{\"id\":0}]"}"""));

        var stream = """
            {"delta":"[{\"id\":"}
            {"delta":"1}]"}
            """;
        Assert.Equal("[{\"id\":1}]", LlmJsonHelper.ParseAntigravityJsonOutput(stream));
        Assert.Equal("plain text", LlmJsonHelper.ParseAntigravityJsonOutput("  plain text  "));
    }

    [Fact]
    public async Task Codex_complete_writes_stdin_reads_output_file_and_checks_stderr_status()
    {
        IReadOnlyList<string>? capturedArgs = null;
        string? capturedStdin = null;
        CliProcessRunner runner = async (exe, args, stdin, _) =>
        {
            Assert.Equal(@"C:\fake\codex.cmd", exe);
            if (args[0] == "login")
                return new CliProcessResult(0, "", "Logged in using ChatGPT\n");

            capturedArgs = args;
            capturedStdin = stdin;
            var outIdx = args.ToList().IndexOf("-o");
            Assert.True(outIdx >= 0 && outIdx + 1 < args.Count);
            await File.WriteAllTextAsync(args[outIdx + 1], """[{"speaker":"HERO","text":"Go"}]""");
            return new CliProcessResult(0, "", "");
        };

        var settings = new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", "gpt-5.3-codex");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\codex.cmd");

        var status = await gw.CheckStatusAsync();
        Assert.True(status.CliFound);
        Assert.True(status.IsAuthenticated);
        Assert.Equal("Logged in using ChatGPT", status.Summary);

        var result = await gw.CompleteAsync("SYS", "USR");
        Assert.Equal("""[{"speaker":"HERO","text":"Go"}]""", result);
        Assert.NotNull(capturedArgs);
        Assert.Equal("exec", capturedArgs![0]);
        Assert.Contains("-m", capturedArgs);
        Assert.Contains("gpt-5.3-codex", capturedArgs);
        Assert.Equal("-", capturedArgs[^1]);
        Assert.Contains("System Instructions:\nSYS", capturedStdin);
        Assert.Contains("User Input:\nUSR", capturedStdin);
    }

    [Fact]
    public async Task OpenCode_complete_and_auth_list_parse_correctly()
    {
        IReadOnlyList<string>? capturedArgs = null;
        string? capturedStdin = null;
        CliProcessRunner runner = (exe, args, stdin, _) =>
        {
            Assert.Equal(@"C:\fake\opencode.exe", exe);
            if (args[0] == "auth")
            {
                Assert.Contains("--standalone", args);
                return Task.FromResult(new CliProcessResult(
                    0,
                    "OpenCode Go       OpenCode Go                 stored\nOpenCode Console  Default                     stored\n",
                    ""));
            }

            capturedArgs = args;
            capturedStdin = stdin;
            var jsonl = """{"type":"text","part":{"type":"text","text":"[{\"speaker\":\"NARRATOR\"}]"}}""";
            return Task.FromResult(new CliProcessResult(0, jsonl, ""));
        };

        var settings = new LlmProviderSettings(LlmProviderKind.OpenCodeCli, "", "", "openai/gpt-4o");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\opencode.exe");

        var status = await gw.CheckStatusAsync();
        Assert.True(status.CliFound);
        Assert.True(status.IsAuthenticated);
        Assert.Contains("2 credential(s)", status.Summary);

        var reply = await gw.CompleteAsync("SYS", "USR");
        Assert.Equal("[{\"speaker\":\"NARRATOR\"}]", reply);
        Assert.NotNull(capturedArgs);
        Assert.Contains("--standalone", capturedArgs!);
        Assert.Contains("--archived", capturedArgs!);
        Assert.Contains("--format", capturedArgs!);
        Assert.Contains("openai/gpt-4o", capturedArgs!);
        Assert.Contains("USR", capturedStdin);
    }

    [Fact]
    public async Task OpenCode_auth_check_ignores_unrecognized_output_lines()
    {
        CliProcessRunner runner = (_, _, _, _) =>
            Task.FromResult(new CliProcessResult(
                0,
                "total 0\r\nsome random banner text\r\n----------------\r\n",
                ""));

        var settings = new LlmProviderSettings(LlmProviderKind.OpenCodeCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\opencode.exe");

        var status = await gw.CheckStatusAsync();
        Assert.True(status.CliFound);
        Assert.False(status.IsAuthenticated);
    }

    [Fact]
    public async Task OpenCode_completion_throws_when_cli_exits_nonzero()
    {
        CliProcessRunner runner = (_, _, _, _) =>
            Task.FromResult(new CliProcessResult(
                1,
                "{\"type\":\"text\",\"part\":{\"type\":\"text\",\"text\":\"partial garbage\"}}",
                "provider.auth: subscription ended"));

        var settings = new LlmProviderSettings(LlmProviderKind.OpenCodeCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\opencode.exe");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => gw.CompleteAsync("SYS", "USR"));
        Assert.Contains("OpenCode CLI failed", ex.Message);
    }

    [Fact(Timeout = 30000)]
    public async Task Large_stdin_is_consumed_without_pipe_deadlock()
    {
        // ~1 MB exceeds any default pipe buffer; the old write-before-read ordering
        // deadlocked here. The child must consume stdin while echoing it on stdout.
        var prompt = new string('x', 1024 * 1024);
        var psi = new ProcessStartInfo
        {
            FileName = "python",
            Arguments = "-c \"import sys; sys.stdout.buffer.write(sys.stdin.buffer.read()); sys.stdout.flush()\"",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            var stdinTask = Task.Run(async () =>
            {
                try
                {
                    await proc.StandardInput.WriteAsync(prompt.AsMemory(), CancellationToken.None);
                }
                catch (IOException)
                {
                    // `cmd /c type` may close its stdout right after echoing 1 MB;
                    // the child has already exited cleanly by then.
                }
                finally
                {
                    proc.StandardInput.Close();
                }
            }, CancellationToken.None);

            await stdinTask;
            await proc.WaitForExitAsync(cts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;

            Assert.Equal(0, proc.ExitCode);
            Assert.Equal(prompt.Length, stdout.Length);
            Assert.Equal(prompt, stdout);
            Assert.True(stderr.Length == 0);
        }
        finally
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // best effort cleanup
            }
            proc.Dispose();
        }
    }

    [Fact]
    public async Task Antigravity_complete_uses_inline_flag_or_stdin_for_long_prompts()
    {
        var invocations = new List<(IReadOnlyList<string> Args, string? Stdin)>();
        CliProcessRunner runner = (_, args, stdin, _) =>
        {
            invocations.Add((args, stdin));
            return Task.FromResult(new CliProcessResult(0, """{"response":"OK_AGY"}""", ""));
        };

        var settings = new LlmProviderSettings(LlmProviderKind.AntigravityCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\agy.exe");

        var shortReply = await gw.CompleteAsync("SYS", "Short book text");
        Assert.Equal("OK_AGY", shortReply);
        Assert.Single(invocations);
        Assert.Null(invocations[0].Stdin);
        Assert.Equal("-p", invocations[0].Args[0]);
        Assert.Contains("Short book text", invocations[0].Args[1]);
        Assert.Contains("--output-format", invocations[0].Args);
        Assert.Contains("--disable-slash-commands", invocations[0].Args);
        Assert.DoesNotContain("--model", invocations[0].Args);

        settings = settings with { Model = "gemini-3-pro" };
        var longBook = new string('x', 6500);
        var longReply = await gw.CompleteAsync("SYS", longBook);
        Assert.Equal("OK_AGY", longReply);
        Assert.Equal(2, invocations.Count);
        Assert.NotNull(invocations[1].Stdin);
        Assert.Contains("stdin", invocations[1].Args[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--disable-slash-commands", invocations[1].Args);
        Assert.Contains("--model", invocations[1].Args);
        Assert.Contains("gemini-3-pro", invocations[1].Args);
        Assert.Contains(longBook, invocations[1].Stdin);
    }

    [Fact]
    public async Task Login_and_logout_launch_official_cli_and_refresh_status()
    {
        var loggedIn = false;
        var interactiveCalls = new List<(string Exe, IReadOnlyList<string> Args)>();
        var headlessCalls = new List<IReadOnlyList<string>>();

        CliProcessRunner runner = (_, args, _, _) =>
        {
            headlessCalls.Add(args);
            if (args is ["login", "status"])
            {
                return Task.FromResult(loggedIn
                    ? new CliProcessResult(0, "", "Logged in using ChatGPT")
                    : new CliProcessResult(1, "", "Not logged in"));
            }

            if (args is ["logout"])
            {
                loggedIn = false;
                return Task.FromResult(new CliProcessResult(0, "Logged out", ""));
            }

            return Task.FromResult(new CliProcessResult(0, "", ""));
        };

        Task<int> Interactive(string exe, IReadOnlyList<string> args, CancellationToken _)
        {
            interactiveCalls.Add((exe, args));
            if (args is ["login"])
                loggedIn = true;
            return Task.FromResult(0);
        }

        var settings = new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\fake\codex.cmd",
            Interactive);

        var before = await gw.CheckStatusAsync();
        Assert.False(before.IsAuthenticated);

        var afterLogin = await gw.LoginAsync();
        Assert.True(afterLogin.IsAuthenticated);
        Assert.Single(interactiveCalls);
        Assert.Equal(["login"], interactiveCalls[0].Args);

        var afterLogout = await gw.LogoutAsync();
        Assert.False(afterLogout.IsAuthenticated);
        Assert.Contains(headlessCalls, a => a.SequenceEqual(["logout"]));
    }

    [Fact]
    public async Task Codex_status_skips_windows_path_alias_warnings_and_extracts_login_line()
    {
        const string warningStderr = """
            WARNING: proceeding, even though we could not create
            PATH aliases: Access is denied. (os error 5) at path "C:\Users\nguye\.codex\tmp\arg0-windows\codex-arg09OnI0k"
            Warning: failed to open login log file C:\Users\nguye\.codex\log\codex-login.log: Access is denied. (os error 5)
            Logged in using ChatGPT
            """;

        CliProcessRunner runner = (_, args, _, _) =>
        {
            Assert.Equal(["login", "status"], args);
            return Task.FromResult(new CliProcessResult(0, "", warningStderr));
        };

        var settings = new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            (_, _) => @"C:\Users\nguye\AppData\Roaming\npm\codex.cmd");

        var status = await gw.CheckStatusAsync();
        Assert.True(status.CliFound);
        Assert.True(status.IsAuthenticated);
        Assert.Equal("Logged in using ChatGPT", status.Summary);
    }

    [Fact]
    public async Task InstallCliAsync_installs_antigravity_and_redetects_executable()
    {
        var installed = false;
        var calls = new List<(string Exe, IReadOnlyList<string> Args)>();
        CliProcessRunner runner = (exe, args, _, _) =>
        {
            calls.Add((exe, args));
            if (args.Any(a => a.Contains("antigravity.google/cli/install", StringComparison.Ordinal)))
            {
                installed = true;
                return Task.FromResult(new CliProcessResult(0, "Installed agy", ""));
            }

            if (args is ["--version"])
                return Task.FromResult(new CliProcessResult(0, "agy 1.6.0", ""));

            return Task.FromResult(new CliProcessResult(0, "", ""));
        };

        var settings = new LlmProviderSettings(LlmProviderKind.AntigravityCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            executableResolver: (_, _) => installed ? @"C:\Users\test\AppData\Local\agy\bin\agy.exe" : null,
            toolResolver: tool => tool switch
            {
                "powershell" => @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
                "bash" => "/bin/bash",
                _ => null,
            });

        var result = await gw.InstallCliAsync();
        Assert.True(result.Succeeded);
        Assert.True(result.Status.CliFound);
        Assert.Equal(@"C:\Users\test\AppData\Local\agy\bin\agy.exe", result.Status.ExecutablePath);
        Assert.Contains(calls, c => c.Args.Any(a => a.Contains("antigravity.google/cli/install", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task InstallCliAsync_installs_codex_and_surfaces_installer_errors()
    {
        var exitCode = 0;
        var installed = false;
        var calls = new List<(string Exe, IReadOnlyList<string> Args)>();
        CliProcessRunner runner = (exe, args, _, _) =>
        {
            calls.Add((exe, args));
            if (args is ["install", "-g", "@openai/codex"])
            {
                if (exitCode == 0)
                {
                    installed = true;
                    return Task.FromResult(new CliProcessResult(0, "added 1 package", ""));
                }

                return Task.FromResult(new CliProcessResult(exitCode, "", "ERROR: EACCES permission denied"));
            }

            if (args is ["login", "status"])
                return Task.FromResult(new CliProcessResult(1, "", "Not logged in"));

            return Task.FromResult(new CliProcessResult(0, "", ""));
        };

        var settings = new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            executableResolver: (_, _) => installed ? @"C:\fake\codex.cmd" : null,
            toolResolver: tool => tool == "npm" ? @"C:\Program Files\nodejs\npm.cmd" : null);

        var okResult = await gw.InstallCliAsync();
        Assert.True(okResult.Succeeded);
        Assert.True(okResult.Status.CliFound);
        Assert.Contains(calls, c => c.Exe == @"C:\Program Files\nodejs\npm.cmd" && c.Args.SequenceEqual(["install", "-g", "@openai/codex"]));

        installed = false;
        exitCode = 1;
        var failResult = await gw.InstallCliAsync();
        Assert.False(failResult.Succeeded);
        Assert.Contains("Install failed (exit 1)", failResult.Summary);
        Assert.Contains("EACCES permission denied", failResult.Summary);
    }

    [Fact]
    public async Task InstallCliAsync_extracts_real_powershell_fatal_error_instead_of_fully_qualified_error_id()
    {
        const string psStderr = """
            Invoke-Install : Fatal: Failed to create staging directory at C:\Users\nguye\AppData\Local\antigravity\staging. Please check write permissions.
            Error details: Access to the path 'C:\Users\nguye\AppData\Local\antigravity\staging' is denied.
            At line:1 char:1
            + irm https://antigravity.google/cli/install.ps1 | iex
            + ~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~
                + CategoryInfo          : NotSpecified: (:) [Write-Error], WriteErrorException
                + FullyQualifiedErrorId : Microsoft.PowerShell.Commands.WriteErrorException,Invoke-Install
            """;

        CliProcessRunner runner = (_, _, _, _) => Task.FromResult(new CliProcessResult(1, "", psStderr));
        var settings = new LlmProviderSettings(LlmProviderKind.AntigravityCli, "", "", "");
        var gw = new LlmGateway(
            new HttpClient(),
            () => settings,
            runner,
            executableResolver: (_, _) => null,
            toolResolver: tool => tool switch
            {
                "powershell" => @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe",
                "bash" => "/bin/bash",
                _ => null,
            });

        var result = await gw.InstallCliAsync();
        Assert.False(result.Succeeded);
        Assert.Contains("Fatal: Failed to create staging directory", result.Summary);
        Assert.DoesNotContain("FullyQualifiedErrorId", result.Summary);
        Assert.DoesNotContain("CategoryInfo", result.Summary);
    }

    [Fact]
    public async Task InstallCliAsync_uses_app_local_cli_tools_when_local_appdata_is_unwritable()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var tempDataDir = Path.Combine(Path.GetTempPath(), "audionovelify-cli-tools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataDir);
        try
        {
            var expectedExe = Path.Combine(tempDataDir, "cli-tools", "agy", "bin", "agy.exe");
            var calls = new List<(string Exe, IReadOnlyList<string> Args)>();
            CliProcessRunner runner = async (exe, args, _, _) =>
            {
                calls.Add((exe, args));
                if (args.Any(a => a.Contains("antigravity.google/cli/install.ps1", StringComparison.Ordinal)))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(expectedExe)!);
                    await File.WriteAllBytesAsync(expectedExe, []);
                    return new CliProcessResult(0, "Installed agy", "");
                }

                if (args is ["--version"])
                    return new CliProcessResult(0, "agy 1.6.0", "");

                return new CliProcessResult(0, "", "");
            };

            var settings = new LlmProviderSettings(LlmProviderKind.AntigravityCli, "", "", "");
            var gw = new LlmGateway(
                new HttpClient(),
                () => settings,
                runner,
                executableResolver: null,
                interactiveRunner: null,
                toolResolver: tool => tool == "powershell"
                    ? @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"
                    : null,
                appDataDir: tempDataDir,
                directoryWritableChecker: _ => false);

            var result = await gw.InstallCliAsync();
            Assert.True(result.Succeeded);
            Assert.True(result.Status.CliFound);
            Assert.Equal(expectedExe, result.Status.ExecutablePath);
            var expectedPrefix = Path.Combine(tempDataDir, "cli-tools");
            Assert.Contains(calls, c => c.Args.Any(a => a.Contains($"$env:LOCALAPPDATA='{expectedPrefix}'", StringComparison.Ordinal)));
        }
        finally
        {
            if (Directory.Exists(tempDataDir))
                Directory.Delete(tempDataDir, true);
        }
    }

    [Fact]
    public async Task Annotator_reviewer_and_persona_work_with_custom_completion_client_and_markdown_fences()
    {
        var annoClient = new StubCompletionClient(
            "```json\n[{\"speaker\":\"ELENA\",\"text\":\"Look!\",\"emotion\":\"happy\",\"intensity\":0.8,\"instruct\":\"Bright.\"}]\n```");
        var annotator = new LlmScriptAnnotator(annoClient, "SYS_ANNO", "USR_ANNO");
        var chunks = await annotator.AnnotateAsync("Look!");
        Assert.Single(chunks);
        Assert.Equal("ELENA", chunks[0].Speaker);
        Assert.Equal("happy", chunks[0].Emotion);
        Assert.Equal("SYS_ANNO", annoClient.LastSystemPrompt);
        Assert.Contains("Look!", annoClient.LastUserPrompt);

        var reviewClient = new StubCompletionClient(
            "Here is the fixed JSON:\n```json\n[{\"id\":0,\"emotion\":\"angry\",\"intensity\":0.9,\"instruct\":\"Sharp.\"}]\n```");
        var reviewer = new LlmScriptReviewer(reviewClient);
        var reviewed = await reviewer.ReviewAsync(new[]
        {
            new ScriptChunk(0, "ELENA", "Stop!", "neutral", 0.3, "Flat.", "pending"),
        });
        Assert.Single(reviewed);
        Assert.Equal("angry", reviewed[0].Emotion);
        Assert.Equal("Sharp.", reviewed[0].Instruct);

        var personaClient = new StubCompletionClient(
            "```json\n{\"description\":\"Crisp young soprano\",\"sample\":\"Time to move.\"}\n```");
        var persona = await new PersonaService(personaClient).GenerateAsync("ELENA", new[] { "Time to move." });
        Assert.Equal("Crisp young soprano", persona.Description);
        Assert.Equal("Time to move.", persona.SampleText);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public string? LastPathAndQuery { get; private set; }
        public string? LastAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastPathAndQuery = request.RequestUri?.PathAndQuery;
            LastAuthorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task ListModelsAsync_discovers_models_across_openai_codex_opencode_and_antigravity()
    {
        var openAiHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"data":[{"id":"qwen3-32b"},{"id":"llama-3.3-70b"},{"id":"qwen3-32b"}]}""",
                Encoding.UTF8,
                "application/json"),
        });

        var gwOpenAi = new LlmGateway(
            new HttpClient(openAiHandler),
            () => new LlmProviderSettings(LlmProviderKind.OpenAiCompatible, "http://localhost:1234/v1", "sk-llm", ""));

        var openAiModels = await gwOpenAi.ListModelsAsync();
        Assert.Null(openAiModels.Error);
        Assert.Equal("/v1/models", openAiHandler.LastPathAndQuery);
        Assert.Equal("Bearer sk-llm", openAiHandler.LastAuthorization);
        Assert.Equal(["llama-3.3-70b", "qwen3-32b"], openAiModels.Models);

        var invoked = new List<(string Exe, IReadOnlyList<string> Args)>();
        CliProcessRunner cliRunner = (exe, args, _, _) =>
        {
            invoked.Add((exe, args));
            if (exe.EndsWith("codex.cmd", StringComparison.OrdinalIgnoreCase))
            {
                const string codexOutput = """
                    WARNING: ignored warning line
                    {
                      "models": [
                        { "slug": "gpt-6-astra", "visibility": "list", "supported_in_api": true, "priority": 2 },
                        { "slug": "gpt-6.1-sol", "visibility": "list", "supported_in_api": true, "priority": 1 },
                        { "slug": "gpt-hidden", "visibility": "hide", "supported_in_api": true, "priority": 0 },
                        { "slug": "gpt-disabled", "visibility": "list", "supported_in_api": false, "priority": 1 }
                      ]
                    }
                    """;
                return Task.FromResult(new CliProcessResult(0, codexOutput, ""));
            }

            if (exe.EndsWith("opencode.exe", StringComparison.OrdinalIgnoreCase))
            {
                const string ocOutput = """
                    opencode-go/claude-haiku-5-5
                    opencode-go/qwen4-max
                    opencode-go/claude-haiku-5-5
                    """;
                return Task.FromResult(new CliProcessResult(0, ocOutput, ""));
            }

            const string agyOutput =
                "\u001b[36mMODEL                     NAME\u001b[0m\n" +
                "---                       ----\n" +
                "WARNING: stale notice\n" +
                "gemini-4-neon-high        Gemini 4 Neon (High)\n" +
                "gemini-4-carbon-high      Gemini 4 Carbon (High)\n";
            return Task.FromResult(new CliProcessResult(0, agyOutput, ""));
        };

        var gwCli = new LlmGateway(
            new HttpClient(),
            () => new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", ""),
            cliRunner,
            (provider, _) => provider switch
            {
                LlmProviderKind.CodexCli => @"C:\fake\codex.cmd",
                LlmProviderKind.OpenCodeCli => @"C:\fake\opencode.exe",
                LlmProviderKind.AntigravityCli => @"C:\fake\agy.exe",
                _ => null,
            });

        var codexModels = await gwCli.ListModelsAsync(new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", ""));
        Assert.Null(codexModels.Error);
        Assert.Equal(["gpt-6.1-sol", "gpt-6-astra"], codexModels.Models);

        var openCodeModels = await gwCli.ListModelsAsync(new LlmProviderSettings(LlmProviderKind.OpenCodeCli, "", "", ""));
        Assert.Null(openCodeModels.Error);
        Assert.Equal(["opencode-go/claude-haiku-5-5", "opencode-go/qwen4-max"], openCodeModels.Models);

        var agyModels = await gwCli.ListModelsAsync(new LlmProviderSettings(LlmProviderKind.AntigravityCli, "", "", ""));
        Assert.Null(agyModels.Error);
        Assert.Equal(["gemini-4-neon-high", "gemini-4-carbon-high"], agyModels.Models);

        Assert.Contains(invoked, c => c.Args.SequenceEqual(["debug", "models"]));
        Assert.Contains(invoked, c => c.Args.SequenceEqual(["models", "--standalone"]));
        Assert.Contains(invoked, c => c.Args.SequenceEqual(["models"]));
    }

    [Fact]
    public void Codex_home_redirects_to_app_data_when_user_codex_dir_is_unwritable_and_formats_cmd_env()
    {
        var tempDataDir = Path.Combine(Path.GetTempPath(), "audionovelify-codex-home-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDataDir);
        try
        {
            var gwUnwritable = new LlmGateway(
                new HttpClient(),
                () => new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", ""),
                processRunner: null,
                executableResolver: null,
                interactiveRunner: null,
                toolResolver: null,
                appDataDir: tempDataDir,
                directoryWritableChecker: _ => false);

            var redirected = gwUnwritable.ResolveCodexHome(forLogin: true);
            var expectedDir = Path.Combine(tempDataDir, "cli-tools", "codex-home");
            Assert.Equal(expectedDir, redirected);
            Assert.True(Directory.Exists(expectedDir));

            var gwWritable = new LlmGateway(
                new HttpClient(),
                () => new LlmProviderSettings(LlmProviderKind.CodexCli, "", "", ""),
                processRunner: null,
                executableResolver: null,
                interactiveRunner: null,
                toolResolver: null,
                appDataDir: tempDataDir,
                directoryWritableChecker: _ => true);

            Assert.Null(gwWritable.ResolveCodexHome(forLogin: true));

            var cmdLine = LlmGateway.BuildWindowsCmdCommandLine(
                @"C:\Program Files\nodejs\codex.cmd",
                ["login"],
                new Dictionary<string, string> { ["CODEX_HOME"] = expectedDir });

            Assert.Equal(
                $"set \"CODEX_HOME={expectedDir}\" && \"C:\\Program Files\\nodejs\\codex.cmd\" \"login\"",
                cmdLine);
        }
        finally
        {
            if (Directory.Exists(tempDataDir))
                Directory.Delete(tempDataDir, true);
        }
    }
}

using System.Text.Json;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// Loads API key material from .perch\test-secrets.json at the repo root.
/// The file is NOT committed (add it to .gitignore or keep it out of git);
/// every field is optional: an absent file or empty string means "no key".
/// This class NEVER exposes key material through any public surface; values
/// are only read into gateway configuration and are never printed.
/// </summary>
public static class TestSecrets
{
    private static readonly Lazy<Secrets> _lazy = new(Load);

    public static Secrets Current => _lazy.Value;

    public sealed record Secrets(
        string ElevenLabsApiKey,
        string GoogleGeminiApiKey,
        string LlmProvider,
        string LlmApiKey,
        string LlmBaseUrl,
        string LlmModel);

    private static Secrets Load()
    {
        var path = FindSecretsPath();
        if (path is null || !File.Exists(path))
            return new("", "", "", "", "", "");

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            return new Secrets(
                GetString(root, "ElevenLabsApiKey"),
                GetString(root, "GoogleGeminiApiKey"),
                GetString(root, "LlmProvider"),
                GetString(root, "LlmApiKey"),
                GetString(root, "LlmBaseUrl"),
                GetString(root, "LlmModel"));
        }
        catch (JsonException)
        {
            // Malformed file: treat as "no keys" rather than crashing the suite.
            return new("", "", "", "", "", "");
        }
    }

    private static string GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()!.Trim()
            : "";

    /// <summary>
    /// Walks up from the test assembly location to find the repo root
    /// (the directory containing AudioNovelify.sln), then .perch\test-secrets.json.
    /// </summary>
    private static string? FindSecretsPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, ".perch", "test-secrets.json");
            if (File.Exists(candidate))
                return candidate;
            if (File.Exists(Path.Combine(dir.FullName, "AudioNovelify.sln")))
                return Path.Combine(dir.FullName, ".perch", "test-secrets.json");
            dir = dir.Parent;
        }
        return null;
    }
}

/// <summary>
/// xunit helper for key-gated tests. Gated tests call
/// <c>KeyGate.RequireKey("ElevenLabsApiKey", output)</c> at the top of a
/// <c>[SkippableFact]</c>: when the key is absent it throws a real xunit
/// <see cref="SkipException"/> and the test reports as SKIPPED; when present,
/// the test body runs. Key material is never echoed into any message or output.
/// </summary>
public static class KeyGate
{
    /// <summary>Skips the current [SkippableFact] when the named secret is absent.</summary>
    public static void RequireKey(string keyName, ITestOutputHelper output)
    {
        var value = keyName switch
        {
            "ElevenLabsApiKey" => TestSecrets.Current.ElevenLabsApiKey,
            "GoogleGeminiApiKey" => TestSecrets.Current.GoogleGeminiApiKey,
            "LlmApiKey" => TestSecrets.Current.LlmApiKey,
            _ => "",
        };

        if (string.IsNullOrWhiteSpace(value))
        {
            var message =
                $"Skipping: no API key configured for '{keyName}'. " +
                "Add it to .perch\\test-secrets.json (see tests\\AudioNovelify.E2E.Tests\\README.md).";
            output.WriteLine(message);
            throw new SkipException(message);
        }
    }

    /// <summary>Gate requiring both LlmApiKey and LlmBaseUrl.</summary>
    public static void RequireLlm(ITestOutputHelper output)
    {
        var s = TestSecrets.Current;
        if (string.IsNullOrWhiteSpace(s.LlmApiKey) || string.IsNullOrWhiteSpace(s.LlmBaseUrl))
        {
            var message =
                "Skipping: LlmApiKey/LlmBaseUrl not configured in .perch\\test-secrets.json " +
                "(see tests\\AudioNovelify.E2E.Tests\\README.md).";
            output.WriteLine(message);
            throw new SkipException(message);
        }
    }
}

/// <summary>
/// xunit v2 has no built-in test skip; Xunit.SkippableFact supplies the
/// <see cref="SkipException"/> used above (and converted to a skipped outcome
/// by its fact attribute). This alias keeps gated code on one name.
/// </summary>
namespace AudioNovelify.Gateway;

/// <summary>
/// Supported LLM backends for script annotation, script review, and character persona generation.
/// </summary>
public enum LlmProviderKind
{
    OpenAiCompatible,
    CodexCli,
    OpenCodeCli,
    AntigravityCli,
    ClaudeCli,
}

/// <summary>
/// Configuration snapshot describing the active LLM backend and its connection or CLI overrides.
/// </summary>
public sealed record LlmProviderSettings(
    LlmProviderKind Provider,
    string BaseUrl,
    string ApiKey,
    string Model,
    string CliExecutablePath = "")
{
    /// <summary>
    /// Parses a persisted configuration provider key into <see cref="LlmProviderKind"/>.
    /// </summary>
    public static LlmProviderKind ParseProvider(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            "codex" or "codexcli" => LlmProviderKind.CodexCli,
            "opencode" or "opencodecli" => LlmProviderKind.OpenCodeCli,
            "antigravity" or "agy" or "antigravitycli" => LlmProviderKind.AntigravityCli,
            "claude" or "claudecli" => LlmProviderKind.ClaudeCli,
            _ => LlmProviderKind.OpenAiCompatible,
        };

    /// <summary>
    /// Converts a <see cref="LlmProviderKind"/> to its persisted configuration string key.
    /// </summary>
    public static string ToConfigKey(LlmProviderKind provider) => provider switch
    {
        LlmProviderKind.CodexCli => "codex",
        LlmProviderKind.OpenCodeCli => "opencode",
        LlmProviderKind.AntigravityCli => "antigravity",
        LlmProviderKind.ClaudeCli => "claude",
        _ => "openai",
    };

    /// <summary>
    /// Returns a human-readable label suitable for UI selection lists and status headers.
    /// </summary>
    public static string DisplayName(LlmProviderKind provider) => provider switch
    {
        LlmProviderKind.CodexCli => "Codex CLI (ChatGPT Login)",
        LlmProviderKind.OpenCodeCli => "OpenCode CLI",
        LlmProviderKind.AntigravityCli => "Antigravity CLI (agy)",
        LlmProviderKind.ClaudeCli => "Claude Code CLI (Claude Login)",
        _ => "OpenAI-compatible (Manual)",
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="provider"/> delegates execution to a local CLI binary.
    /// </summary>
    public static bool IsCliProvider(LlmProviderKind provider) =>
        provider != LlmProviderKind.OpenAiCompatible;

    /// <summary>
    /// Returns placeholder guidance for the model override input for <paramref name="provider"/>.
    /// </summary>
    public static string DefaultModelPlaceholder(LlmProviderKind provider) => provider switch
    {
        LlmProviderKind.CodexCli => "(Codex default, e.g. gpt-5.3-codex)",
        LlmProviderKind.OpenCodeCli => "(OpenCode default, e.g. provider/model)",
        LlmProviderKind.AntigravityCli => "(Antigravity default)",
        LlmProviderKind.ClaudeCli => "(Claude default, e.g. sonnet)",
        _ => "qwen",
    };
}

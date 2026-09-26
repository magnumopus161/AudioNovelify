namespace AudioNovelify.Gateway;

public sealed record AppConfig(
    string LlmBaseUrl,
    string LlmApiKey,
    string LlmModel,
    string AnnotateSystemPrompt,
    string AnnotateUserPrompt,
    string ReviewSystemPrompt,
    string SidecarBaseUrl,
    string SidecarPythonExe,
    string SidecarScriptPath,
    IReadOnlyDictionary<string, string> Aliases,
    IReadOnlyDictionary<string, string> VoiceAssignments,
    IReadOnlyDictionary<string, string> AdapterAssignments,
    string DefaultVoice)
{
    public const string DefaultAnnotateSystem =
        "Split book text into JSON chunks with speaker, text, emotion, intensity, instruct.";
    public const string DefaultAnnotateUser = "Annotate this book text as a JSON array:";
    public const string DefaultReviewSystem =
        "Fix emotion labels to match each line's dialogue act. Reply with a JSON array of {id,emotion,intensity,instruct} only.";

    public static string ResolveScriptPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var fromEnv = Environment.GetEnvironmentVariable("AUDIOMANUALIFY_SHIM");
        if (!string.IsNullOrWhiteSpace(fromEnv) && File.Exists(fromEnv)) return fromEnv;
        return Path.Combine(AppContext.BaseDirectory, "engine", "shim.py");
    }
}

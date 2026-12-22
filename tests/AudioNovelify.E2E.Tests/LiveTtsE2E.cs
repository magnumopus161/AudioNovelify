using AudioNovelify.Core;
using AudioNovelify.Gateway;
using Xunit;
using Xunit.Abstractions;

namespace AudioNovelify.E2E.Tests;

/// <summary>
/// KEY-GATED (real ElevenLabs API): synthesizes one short Vietnamese line and
/// one short English line through the real TtsGateway. Only runs when
/// ElevenLabsApiKey is present in .perch\test-secrets.json; otherwise the test
/// reports as skipped (Xunit.SkippableFact). Key material is never printed.
/// </summary>
public sealed class LiveTtsE2E(ITestOutputHelper output)
{
    [SkippableFact]
    public async Task ElevenLabs_SynthesizesViAndEn_Lines()
    {
        KeyGate.RequireKey("ElevenLabsApiKey", output);

        var workDir = Path.Combine(Path.GetTempPath(), "AudioNovelifyE2E",
            "live-tts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        var gateway = new TtsGateway(
            new HttpClient { Timeout = TimeSpan.FromMinutes(2) },
            () => new TtsProviderSettings(
                TtsProviderKind.ElevenLabs,
                "https://api.elevenlabs.io/v1",
                TestSecrets.Current.ElevenLabsApiKey,
                "eleven_multilingual_v2",
                "21m00Tcm4TlvDq8ikWAM"));

        var lines = new (string Lang, ScriptChunk Chunk)[]
        {
            ("vi", new ScriptChunk(1, "NARRATOR",
                "Trời bắt đầu tối dần trên bến cảng.", "neutral", 0.5, "", "pending", Lang: "vi")),
            ("en", new ScriptChunk(2, "NARRATOR",
                "The rain began to fall over the quiet harbor.", "neutral", 0.5, "", "pending", Lang: "en")),
        };

        foreach (var (lang, chunk) in lines)
        {
            var wav = await gateway.SpeakAsync(
                chunk,
                new TtsOptions("standard", "cpu", lang, "Ryan", Seed: 7));

            Assert.NotNull(wav);
            Assert.True(wav.Length > 44 + 24_000, $"{lang} wav too small: {wav.Length} bytes");

            var path = Path.Combine(workDir, $"live_{lang}.wav");
            await File.WriteAllBytesAsync(path, wav);

            using var reader = new NAudio.Wave.AudioFileReader(path);
            Assert.True(reader.TotalTime.TotalMilliseconds > 300,
                $"{lang} clip suspiciously short: {reader.TotalTime.TotalMilliseconds:F0} ms");
            Assert.Equal(1, reader.WaveFormat.Channels);
            output.WriteLine($"Live TTS ({lang}): {reader.TotalTime.TotalMilliseconds:F0} ms, {wav.Length} bytes.");
        }

        output.WriteLine("LiveTtsE2E complete (real ElevenLabs API).");
    }
}
using AudioNovelify.AnnotationStudio.Parsing;
using AudioNovelify.Core;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests.Parsing;

public class LineTyperTests
{
    private static LineTyper BuildTyper() => new(new CastResolver(
        castNames: new[] { "Lan", "Minh" },
        aliasOf: new Dictionary<string, string> { ["Minh T\u1ea5n"] = "Minh" }));

    // ---------- narration ----------

    [Fact]
    public void PlainProse_IsNarration_FullConfidence()
    {
        var lines = BuildTyper().Parse("The sun set over the hills. Nobody spoke.");
        var line = Assert.Single(lines);
        Assert.Equal(LineKind.Narration, line.Kind);
        Assert.Equal("NARRATOR", line.Speaker);
        Assert.Equal(1.0, line.Confidence);
        Assert.False(line.NeedsLlm(EscalationGate.DefaultThreshold));
    }

    [Fact]
    public void EmptyOrNullInput_EmptyResultNeverThrows()
    {
        Assert.Empty(BuildTyper().Parse(null));
        Assert.Empty(BuildTyper().Parse("   "));
        Assert.Empty(new LineTyper().Parse(string.Empty));
    }

    // ---------- dialogue ----------

    [Fact]
    public void DialogueWithNamedTag_AttributedToCastMember()
    {
        var lines = BuildTyper().Parse("Minh n\u00f3i: \"\u0110i th\u00f4i!\"");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("Minh", dialogue.Speaker);
        Assert.Equal(TagKind.Named, dialogue.TagKind);
        Assert.True(dialogue.Confidence >= 0.7, $"confidence was {dialogue.Confidence}");
    }

    [Fact]
    public void DialogueWithAliasTag_EmitsCanonicalName()
    {
        var lines = BuildTyper().Parse("\"Xin ch\u00e0o.\", Minh T\u1ea5n n\u00f3i.");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("Minh", dialogue.Speaker);
    }

    [Fact]
    public void DialogueNoTag_NarratorWithLowerConfidence()
    {
        // Ambiguous case from the brief: no tag -> narrator, lower confidence.
        // (Plain prose with no said-verb and no colon, so no tag pattern fires.)
        var lines = BuildTyper().Parse("R\u1ed3i c\u00f3 ti\u1ebfng: \"Ai \u1ed1?\"");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal(TagKind.None, dialogue.TagKind);
        Assert.True(dialogue.Confidence < 0.7);
    }

    [Fact]
    public void NarrationAroundDialogue_SplitIntoTypedLines()
    {
        var lines = BuildTyper().Parse("Bu\u1ed5i s\u00e1ng. Lan k\u00eau: \"U\u1ed1ng c\u00e0 ph\u00e0 kh\u00f4ng?\" H\u1ecd c\u00f9ng c\u01b0\u1eddii.");
        Assert.Equal(LineKind.Narration, lines[0].Kind);
        Assert.Equal(LineKind.Dialogue, lines[1].Kind);
        Assert.Equal("Lan", lines[1].Speaker);
        Assert.Equal(LineKind.Narration, lines[2].Kind);
    }

    // ---------- thought ----------

    [Fact]
    public void ThoughtVerbClassifiesAsThought()
    {
        var lines = BuildTyper().Parse("She thought, \u201CI should go now.\u201D");
        var thought = Assert.Single(lines, l => l.Kind == LineKind.Thought);
        Assert.Equal("I should go now.", thought.Text);
    }

    [Fact]
    public void SingleQuotes_ClassifiedAsThought()
    {
        var lines = BuildTyper().Parse("Lan wondered if he'd notice. 'Maybe not,' she thought.");
        // Second quoted span is single-quoted -> thought.
        Assert.Contains(lines, l => l.Kind == LineKind.Thought);
    }

    // ---------- quote hygiene ----------

    [Fact]
    public void QuoteChars_TrimmedFromLineText()
    {
        var lines = BuildTyper().Parse("John said \u201CHello.\u201D");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("Hello.", dialogue.Text);
        Assert.DoesNotContain("\u201C", dialogue.Text);
        Assert.DoesNotContain("\u201D", dialogue.Text);
    }

    [Fact]
    public void UnclosedQuote_DoesNotThrow_AndFlagsLowConfidence()
    {
        var lines = BuildTyper().Parse("John said \u201CHello and never closed");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.True(dialogue.UnclosedQuote);
        Assert.True(dialogue.NeedsLlm(0.7));
    }

    [Fact]
    public void GarbageQuotes_NeverThrow()
    {
        var lines = BuildTyper().Parse("\u201D\u300F\u00BB\"'\"'\u300D");
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.InRange(l.Confidence, 0.0, 1.0));
    }

    // ---------- ScriptChunk mapping ----------

    [Fact]
    public void ToChunk_PendingForConfidentLines_NeedsLlmForLow()
    {
        var typer = BuildTyper();
        var lines = typer.Parse("Minh n\u00f3i: \"\u0110i th\u00f4i!\"\n\nC\u00f3 ti\u1ebfng: \"Ai \u1ed1?\"");
        var confident = lines.First(l => l.Kind == LineKind.Dialogue && l.Confidence >= 0.7);
        var unsure = lines.First(l => l.Kind == LineKind.Dialogue && l.Confidence < 0.7);

        var passChunk = typer.ToChunk(confident, 0, EscalationGate.DefaultThreshold);
        var flagChunk = typer.ToChunk(unsure, 1, EscalationGate.DefaultThreshold);

        Assert.Equal(LineTyper.StatusPending, passChunk.Status);
        Assert.Equal(LineTyper.StatusNeedsLlm, flagChunk.Status);
        Assert.Equal("neutral", passChunk.Emotion);
        Assert.Equal(0.5, passChunk.Intensity);
    }

    [Fact]
    public void ParagraphBreak_EmitsPauseHint()
    {
        var lines = BuildTyper().Parse("\"\u0110\u00e2y.\" Lan n\u00f3i.\n\nS\u00e1ng h\u00f4m sau.");
        var dialogue = lines.First(l => l.Kind == LineKind.Dialogue);
        Assert.NotNull(dialogue.PauseAfterMs);
    }

    [Fact]
    public void DefaultSpeaker_UsedForTaglessDialogue()
    {
        var typer = new LineTyper(CastResolver.Empty);
        var lines = typer.Parse("\"C\u1eeda m\u1edf ra.\" DefaultSpeaker probe.", defaultSpeaker: "Lan");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("Lan", dialogue.Speaker);
    }

    // ---------- per-language smoke: JA / ZH ----------

    [Fact]
    public void JaDialogue_TaggedSpeaker()
    {
        var typer = new LineTyper(new CastResolver(new[] { "\u592a\u90ce" }, null));
        var lines = typer.Parse("\u300c\u3053\u3093\u306b\u3061\u306f\u300d\u3068\u592a\u90ce\u306f\u8a00\u3063\u305f\u3002");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("\u592a\u90ce", dialogue.Speaker);
    }

    [Fact]
    public void ZhDialogue_TaggedSpeaker()
    {
        var typer = new LineTyper(new CastResolver(new[] { "\u5c0f\u660e" }, null));
        var lines = typer.Parse("\u5c0f\u660e\u8bf4\uff1a\u201c\u4f60\u597d\u3002\u201d");
        var dialogue = Assert.Single(lines, l => l.Kind == LineKind.Dialogue);
        Assert.Equal("\u5c0f\u660e", dialogue.Speaker);
    }
}
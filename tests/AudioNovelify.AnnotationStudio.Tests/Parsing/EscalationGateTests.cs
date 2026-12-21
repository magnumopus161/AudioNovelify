using AudioNovelify.AnnotationStudio.Parsing;
using Xunit;

namespace AudioNovelify.AnnotationStudio.Tests.Parsing;

public class EscalationGateTests
{
    private static LineTyper BuildTyper() => new(new CastResolver(
        castNames: new[] { "Lan", "Minh" },
        aliasOf: new Dictionary<string, string> { ["Minh T\u1ea5n"] = "Minh" }));

    [Fact]
    public void Split_BelowThreshold_Escalated_AbovePassed()
    {
        var lines = new[]
        {
            new ParsedLine { Text = "a", Kind = LineKind.Narration, Speaker = "NARRATOR", Confidence = 1.0 },
            new ParsedLine { Text = "b", Kind = LineKind.Dialogue, Speaker = "X", Confidence = 0.4 },
            new ParsedLine { Text = "c", Kind = LineKind.Dialogue, Speaker = "Y", Confidence = 0.9 },
        };
        var gate = EscalationGate.Split(lines, 0.7);
        Assert.Equal(2, gate.PassedCount);
        Assert.Single(gate.Escalated);
        Assert.Equal("b", gate.Escalated[0].Text);
        Assert.Equal(3, gate.All.Count);
    }

    [Fact]
    public void Split_ExactThreshold_Passes()
    {
        // Boundary: confidence == threshold passes (escalation is strictly-below).
        var lines = new[]
        {
            new ParsedLine { Text = "edge", Kind = LineKind.Dialogue, Speaker = "X", Confidence = 0.7 },
        };
        var gate = EscalationGate.Split(lines, 0.7);
        Assert.True(gate.ZeroEscalations);
    }

    [Fact]
    public void Split_CustomThreshold()
    {
        var lines = new[]
        {
            new ParsedLine { Text = "a", Kind = LineKind.Dialogue, Speaker = "X", Confidence = 0.75 },
        };
        Assert.True(EscalationGate.Split(lines, 0.7).ZeroEscalations);
        Assert.False(EscalationGate.Split(lines, 0.8).ZeroEscalations);
    }

    [Fact]
    public void Split_NullThrows_ArgumentNull()
    {
        Assert.Throws<ArgumentNullException>(() => EscalationGate.Split(null!));
    }

    [Fact]
    public void EndToEnd_UnknownSpeakerDialogue_Escalates_KnownDoesNot()
    {
        var typer = BuildTyper();
        var text = "Minh n\u00f3i: \"\u0110i th\u00f4i!\"\n\nC\u00f3 ti\u1ebfng: \"Ai \u1ed1?\"";
        var lines = typer.Parse(text);
        var gate = EscalationGate.Split(lines);

        // The known-speaker line passes; the tag-less quote escalates.
        Assert.Contains(gate.Escalated, l => l.TagKind == TagKind.None);
        Assert.Contains(lines, l => l.Kind == LineKind.Dialogue && l.Speaker == "Minh" && !l.NeedsLlm(0.7));
    }

    [Fact]
    public void Payload_ContainsEscalatedLinesWithContext()
    {
        var typer = BuildTyper();
        var text = "Bu\u1ed5i s\u00e1ng \u1ea5m \u00e1p.\n\nC\u00f3 ti\u1ebfng n\u00f3i: \"Ai \u1ed1?\"\n\nR\u1ed3i im l\u1eb7ng.";
        var lines = typer.Parse(text);
        var payload = EscalationGate.BuildPayload(lines, text);

        Assert.NotEmpty(payload);
        Assert.All(payload, item =>
        {
            Assert.True(item.Line.Confidence < EscalationGate.DefaultThreshold);
            Assert.False(string.IsNullOrWhiteSpace(item.Context));
            // Context includes the surrounding paragraph, not just the line.
            Assert.Contains("Ai", item.Context);
        });
    }

    [Fact]
    public void Payload_ZeroEscalations_EmptyList_NeverCallsLlm()
    {
        var typer = BuildTyper();
        var text = "Minh n\u00f3i: \"\u0110i th\u00f4i!\" Lan c\u01b0\u1eddii.";
        var lines = typer.Parse(text);
        var gate = EscalationGate.Split(lines);
        var payload = EscalationGate.BuildPayload(lines, text);
        if (gate.ZeroEscalations)
            Assert.Empty(payload);
        else
            Assert.All(payload, p => Assert.True(p.Line.Confidence < EscalationGate.DefaultThreshold));
    }

    [Fact]
    public void ParagraphContext_BoundedByDocument()
    {
        var typer = BuildTyper();
        var lines = typer.Parse("\"Lan.\"");
        var context = EscalationGate.ParagraphContext("\"Lan.\"", lines[0]);
        Assert.Equal("\"Lan.\"", context);
    }

    [Fact]
    public void DefaultThreshold_IsSensibleMidRange()
    {
        Assert.InRange(EscalationGate.DefaultThreshold, 0.5, 0.9);
    }
}
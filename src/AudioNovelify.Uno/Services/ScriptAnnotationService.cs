using System.Collections.Concurrent;
using AudioNovelify.AnnotationStudio;
using AudioNovelify.BookImport;
using AudioNovelify.Core;
using AudioNovelify.Gateway;
using AudioNovelify.Infrastructure;
using AudioNovelify.UI;

namespace AudioNovelify.Uno.Services;

public sealed record AnnotationSettings(
    string? Preamble,
    string FallbackSystemPrompt,
    string FallbackUserPrompt,
    bool UseFullLlm);

/// <summary>Chunks of the annotated chapters; <see cref="ChapterIndexes"/> is parallel to <see cref="Chunks"/>.</summary>
public sealed record BookAnnotation(
    IReadOnlyList<ScriptChunk> Chunks,
    IReadOnlyList<int?> ChapterIndexes,
    IReadOnlyList<SceneCueRecord> Cues,
    int SectionCount,
    int FailedSectionCount,
    int SingleShotChapterCount,
    AnnotationAttributionStats Stats,
    SceneSummaryAccumulator Accumulator);

/// <summary>Chapter-by-chapter Generate and Review, plus the running-job registry behind Cancel.</summary>
public static class ScriptAnnotationService
{
    private static readonly ConcurrentDictionary<(string Store, int ProjectId), CancellationTokenSource> Jobs = new();

    public static bool IsRunning(string store, int projectId) => Jobs.ContainsKey((store, projectId));

    /// <summary>Starts a cancellable job, or returns null when one is already running for the project.</summary>
    public static CancellationTokenSource? TryStart(string store, int projectId)
    {
        var cts = new CancellationTokenSource();
        return Jobs.TryAdd((store, projectId), cts) ? cts : null;
    }

    public static void Cancel(string store, int projectId)
    {
        if (Jobs.TryGetValue((store, projectId), out var cts))
            cts.Cancel();
    }

    public static void Finish(string store, int projectId)
    {
        if (Jobs.TryRemove((store, projectId), out var cts))
            cts.Dispose();
    }

    /// <summary>
    /// Annotates the given chapters of <paramref name="bookText"/> in order, carrying the scene
    /// memory across them. Writes nothing: a cancelled run leaves the stored script as it was.
    /// </summary>
    public static async Task<BookAnnotation> AnnotateAsync(
        ILlmCompletionClient llm,
        string bookText,
        IReadOnlyList<BookChapter> chapters,
        AnnotationSettings settings,
        SceneSummaryAccumulator? seed,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var bookChapterCount = BookChapters.Split(bookText).Count;
        var runner = new SectionAnnotationRunner(llm);
        var accumulator = seed ?? new SceneSummaryAccumulator();
        var chunks = new List<ScriptChunk>();
        var indexes = new List<int?>();
        var cues = new List<SceneCueRecord>();
        int sections = 0, failed = 0, singleShot = 0, deterministic = 0, escalated = 0, calls = 0;

        for (var i = 0; i < chapters.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var chapter = chapters[i];
            var text = chapter.Slice(bookText).Trim();
            if (text.Length == 0)
                continue;

            var label = chapters.Count > 1 ? $"chapter {i + 1} of {chapters.Count}, " : "";
            var state = await runner.AnnotateAsync(
                text,
                AnnotationPromptBuilder.DefaultSystemPrompt,
                settings.Preamble,
                p => onProgress?.Invoke($"Annotating {label}scene {p.Done} of {p.Total}..."),
                settings.UseFullLlm,
                accumulator,
                ct);
            var result = state.Result;
            accumulator = state.Accumulator;

            var chapterChunks = result.Chunks;
            if (chapterChunks.Count == 0)
            {
                onProgress?.Invoke($"Annotating {label}falling back to single-shot...");
                chapterChunks = await new LlmScriptAnnotator(llm, settings.FallbackSystemPrompt, settings.FallbackUserPrompt)
                    .AnnotateAsync(text, ct);
                singleShot++;
            }
            ct.ThrowIfCancellationRequested();

            foreach (var chunk in chapterChunks)
            {
                // Id 0: these are new chunks, not existing rows; the store matches them by content.
                chunks.Add(chunk with { Id = 0 });
                indexes.Add(chapter.Index);
            }

            // In a chaptered book, image generation looks a cue up by chapter index.
            if (bookChapterCount == 1)
                cues.AddRange(result.Cues);
            else if (result.Cues.Count > 0)
                cues.Add(result.Cues[0] with { SectionIndex = chapter.Index });

            sections += result.SectionCount;
            failed += result.FailedSectionCount;
            deterministic += result.Stats.DeterministicLineCount;
            escalated += result.Stats.EscalatedLineCount;
            calls += result.Stats.LlmCallCount;
        }

        return new BookAnnotation(
            chunks, indexes, cues, sections, failed, singleShot,
            new AnnotationAttributionStats(deterministic, escalated, calls), accumulator);
    }

    /// <summary>
    /// The whole script with one chapter's rows swapped for new chunks, ready for
    /// <see cref="ProjectStore.ReplaceScriptAsync"/>. Other chapters keep their row Ids.
    /// </summary>
    public static (List<ScriptChunk> Chunks, List<int?> ChapterIndexes) MergeChapter(
        IReadOnlyList<ScriptRow> existing,
        int chapterIndex,
        IReadOnlyList<ScriptChunk> replacement)
    {
        if (existing.Any(r => r.ChapterIndex is null))
            throw new InvalidOperationException(
                "The current script has no chapter information. Run Generate Annotated Script once first.");

        var merged = existing
            .Where(r => r.ChapterIndex != chapterIndex)
            .Select(r => (Chunk: ToChunk(r), Chapter: r.ChapterIndex))
            .Concat(replacement.Select(c => (Chunk: c, Chapter: (int?)chapterIndex)))
            .OrderBy(x => x.Chapter)
            .ToList();
        return (merged.Select(x => x.Chunk).ToList(), merged.Select(x => x.Chapter).ToList());
    }

    /// <summary>Reviews one chapter per LLM call. Writes nothing.</summary>
    public static async Task<IReadOnlyList<ScriptChunk>> ReviewAsync(
        ILlmCompletionClient llm,
        IReadOnlyList<ScriptRow> rows,
        string? systemPrompt,
        Action<string>? onProgress,
        CancellationToken ct)
    {
        var reviewer = new LlmScriptReviewer(llm, systemPrompt);
        var groups = rows.GroupBy(r => r.ChapterIndex).ToList();
        var reviewed = new List<ScriptChunk>(rows.Count);
        for (var i = 0; i < groups.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (groups.Count > 1)
                onProgress?.Invoke($"Reviewing chapter {i + 1} of {groups.Count}...");
            reviewed.AddRange(await reviewer.ReviewAsync(groups[i].Select(ToChunk).ToList(), ct));
        }
        ct.ThrowIfCancellationRequested();
        return reviewed;
    }

    private static ScriptChunk ToChunk(ScriptRow r) =>
        new(r.Id, r.Speaker, r.Text, r.Emotion, r.Intensity, r.Instruct, r.Status, r.PauseAfterMs);
}

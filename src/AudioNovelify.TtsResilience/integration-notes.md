# TtsResilience — integration notes

Hardening layer for the TTS HTTP path: retry with exponential backoff,
Retry-After support, per-request timeout, rate-limit guard, and a stable
failure taxonomy. Deliberately a **new project with a Core-only reference**
so nothing owned by sibling threads (Gateway, Infrastructure, Uno) had to be
edited to land it, and so this project's compile graph can't be broken by
their in-flight work.

## What's in the box

| File | Purpose |
|---|---|
| `TtsFailureKind.cs` | Enum: `Auth`, `RateLimited`, `Server`, `Timeout`, `InvalidResponse`, `Network`. Callers branch on this instead of matching message strings. |
| `TtsRequestException.cs` | Exception carrying `Kind`, `StatusCode`, the `ScriptChunk` being rendered, and the provider label + response body (truncated) in `Message`. Static `Classify` maps arbitrary exceptions onto the taxonomy. |
| `TtsResilienceOptions.cs` | `MaxRetries` (2), `RequestTimeout` (120s), `BaseBackoff` (1s, doubles per attempt), `MaxRetryAfter` (60s cap on hostile Retry-After), `MinRequestInterval` (200ms), `MaxErrorBodyChars` (240). `RetriesFor(kind)` encodes policy: auth and invalid-response never retry; rate-limited/server/timeout/network retry. |
| `MinIntervalGate.cs` | Capacity-1 token bucket guaranteeing min wall-clock spacing between sends (default 200ms). First pass free. `interval <= 0` disables it. |
| `ResilientTtsSender.cs` | The send loop: builds a fresh request per attempt, linked `CancellationTokenSource` with `CancelAfter(RequestTimeout)` per attempt, retries per policy, honors `Retry-After` (floored at computed backoff, capped at `MaxRetryAfter`), gates every send through `MinIntervalGate`, buffers the success body, applies an optional `transform` (e.g. PCM→WAV wrap). Throws `TtsRequestException` only. Caller cancellation (`ct.IsCancellationRequested`) propagates as `OperationCanceledException` without retry. |

## Wiring steps for the TtsGateway owner (single small edit)

All inside `src/AudioNovelify.Gateway/TtsGateway.cs` — no signature or
public-behavior changes for existing callers.

1. **Project reference** — in `AudioNovelify.Gateway.csproj` add:
   ```xml
   <ProjectReference Include="..\AudioNovelify.TtsResilience\AudioNovelify.TtsResilience.csproj" />
   ```

2. **Field + ctor** — add one field, initialize in both constructors (keep
   the two existing ctor signatures untouched):
   ```csharp
   private readonly ResilientTtsSender _resilient = new(/* default options */);
   ```
   Optionally accept a `TtsResilienceOptions?` via a third optional ctor
   parameter if callers need to tune it.

3. **Route the three speak paths + two voice-design paths through the sender.**
   Replace each `_http.SendAsync` + `EnsureSuccessAsync` pair with a
   `ResilientTtsSender.SendAsync` call. Examples:

   - `PostOpenAiSpeechAsync` (OpenAI-compatible):
     ```csharp
     return await _resilient.SendAsync(() => {
         var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/audio/speech")
         { Content = JsonContent.Create(payload) };
         if (!string.IsNullOrWhiteSpace(settings.ApiKey))
             req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
         return req;
     }, "OpenAI TTS", ct, chunk);
     ```
   - `SpeakElevenLabsAsync`: same shape, header `xi-api-key`, plus
     `transform: WrapPcm24kMonoAsWav`.
   - `SpeakLocalSidecarAsync`, `VoiceDesignLocalSidecarAsync`,
     `VoiceDesignElevenLabsAsync`: same shape (voice-design passes no chunk).
     For sidecar voice-design, set `MinRequestInterval` to zero via options if
     you don't want local latency gating (a local sidecar has no rate limit).

4. **Delete/retire `EnsureSuccessAsync`** once no call sites remain — the
   sender now includes the (truncated) response body in every failure message
   for every provider, which was the point of the exercise.

5. **Callers that want to branch** (e.g. BatchRenderer retry classification,
   Pipeline error UX) should catch `TtsRequestException` and switch on
   `Kind` / `StatusCode` / `Chunk`. Do not retry `Auth` in caller code — the
   sender already refuses to, and so should you.

6. **Config knob (optional)** — `TtsOptions` could grow an optional
   `TimeSpan? RequestTimeout = null` that maps onto
   `TtsResilienceOptions.RequestTimeout` per call. Not required for the
   default behavior (120s covers every provider path).

### Rate-limit sharing

Each sender owns one gate. If several senders point at the same cloud
endpoint (e.g. an ElevenLabs sender and an OpenAI-compatible sender behind
the same proxy), share one gate: construct the second sender, then
`sender2`-style sharing isn't exposed — instead construct both with the same
`TtsResilienceOptions` and, if sharing matters, replace one gate via a future
ctor overload. Default posture: one sender per provider is fine; the 200ms
interval already prevents 429 storms within a single render loop.

## Test coverage (tests/AudioNovelify.TtsResilience.Tests)

17 tests, all green (`dotnet test tests\AudioNovelify.TtsResilience.Tests`):

- 429 + Retry-After retried then succeeds, header delay honored over backoff
- 500 exhausts 1+2 retries with exponential backoff (1s, 2s), then throws `Server`
- Hanging provider cancelled by per-request timeout, retried, then `Timeout`
- 401 and 403 classified `Auth`, never retried
- Response body included in message (and truncated at `MaxErrorBodyChars`)
- Network failure → `Network` kind; caller cancellation not retried/reclassified
- Rate gate: 200ms spacing between sends (virtual clock, exact assertions),
  disabled at zero interval, enabled by default at 200ms
- Hostile `Retry-After: 3600` capped at `MaxRetryAfter`; lazy `Retry-After: 0`
  floored at computed backoff
- Success `transform` applied exactly once; defaults match the brief
  (2 retries, 120s timeout, 200ms interval)

Tests use a fake sleep/clock seam (internal ctor) so the suite runs in ~4s
with no real waiting.
# Image-Illustration Subsystem — Research Analysis

Date: 2026-12-21 · For: AudioNovelify scene-illustration feature (one image per script chunk).

---

## Part A.1 — Google image generation (Gemini "Nano Banana" / Imagen)

**Verdict: use the Gemini Developer API `generateContent` endpoint with an image-capable model.
Imagen models are no longer served through the Gemini API** (per third-party guides checked
Oct 2026; mark [unverified] — see sources note below).

### Endpoint
```
POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent
Content-Type: application/json
x-goog-api-key: {API_KEY}
```
- Host: `generativelanguage.googleapis.com` (Gemini Developer API). Vertex AI offers the same
  models under Google Cloud contracts (different URL + OAuth).
- **Auth header: `x-goog-api-key`** (confirmed in official REST guide pattern and multiple
  2026 cURL guides). Standard AI Studio keys; billing must be enabled (image models are not
  on the free tier).

### Request JSON (minimal text→image)
```json
{
  "contents": [
    { "parts": [ { "text": "..." } ] }
  ],
  "generationConfig": {
    "responseModalities": ["IMAGE"],
    "imageConfig": { "aspectRatio": "16:9", "imageSize": "1K" }
  }
}
```
- `responseModalities`: `["IMAGE"]` or `["TEXT", "IMAGE"]`.
- `imageConfig.aspectRatio`: `1:1`, `2:3`, `3:2`, `3:4`, `4:3`, `4:5`, `5:4`, `9:16`, `16:9`, `21:9` (set varies by model).
- `imageConfig.imageSize`: `512`, `1K`, `2K`, `4K`.
- Reference images (character consistency / editing): add another part with
  `{"inlineData": {"mimeType": "image/png", "data": "<base64>"}}` before the text part.
- **Seed:** Gemini image models do not expose a seed parameter in `generationConfig`
  ([unverified] — Imagen's older `parameters.seed` did; Gemini image lane reportedly does not).
  Consistency must come from prompt + reference images (see A.3).
- **Negative prompt:** no native field on the Gemini image lane; prepend/append "Avoid: ..."
  phrasing into the prompt text.

### Response JSON
```json
{
  "candidates": [
    {
      "content": {
        "parts": [
          { "text": "..." },
          { "inlineData": { "mimeType": "image/png", "data": "<base64 png>" } }
        ]
      },
      "finishReason": "STOP"
    }
  ],
  "promptFeedback": { ... }
}
```
Image bytes live in `candidates[0].content.parts[].inlineData.data` (base64). Failure modes to
surface: HTTP non-2xx (error JSON with `error.message`), 200-with-no-image (safety block —
check `promptFeedback.blockReason` / `finishReason` like `IMAGE_SAFETY`), quota 429.

### Model names (Dec 2026)
| Marketing name | Model ID | Notes |
|---|---|---|
| Nano Banana 2.1 | `gemini-nano-banana-2.1` | newest, Oct 2026 [unverified — third-party source only] |
| Nano Banana 2 | `gemini-3.1-flash-image` | GA, best default |
| Nano Banana 2 Lite | `gemini-3.1-flash-lite-image` | GA, cheapest |
| Nano Banana Pro | `gemini-3-pro-image` | premium, text-heavy art |
| Nano Banana (original) | `gemini-2.5-flash-image` | deprecated, shutdown 2027-03-15 |

### Pricing (third-party guide, checked Oct 2026 — [unverified] against Google's live pricing page)
Per output image: `$0.0336` (Lite / 2.1 @1K) up to `$0.24` (Pro @4K). `gemini-3.1-flash-image`
≈ `$0.067` @1K. Batch mode halves price. Input tokens (prompt/reference images) billed
separately, small share.

### Implementation choice for AudioNovelify
Raw REST via `HttpClient` (no SDK dependency needed): default model
`gemini-3.1-flash-image`, map Width/Height → nearest `aspectRatio`, size bucket → `imageSize`,
append negative-prompt text, support reference-image part.

---

## Part A.2 — Local generation: ComfyUI HTTP API (Civitai has NO generation API)

Civitai is a **model registry only** (download checkpoints/LoRAs). Generation goes through
**ComfyUI's built-in HTTP server** (docs.comfy.org, confirmed):

### Endpoints (all JSON except /view)
| Route | Method | Purpose |
|---|---|---|
| `/prompt` | POST | Validate + queue workflow. Body: `{"prompt": <workflow JSON>, "client_id": "<guid>"}`. Success: `{"prompt_id": "...", "number": N, "node_errors": {}}`. Validation failure: `{"error": ..., "node_errors": ...}` (non-200). |
| `/history/{prompt_id}` | GET | `{}` while unknown/pending; once done: `{"<prompt_id>": {"status": {...}, "outputs": {"<nodeId>": {"images": [{"filename","subfolder","type"}]}}}}` |
| `/view?filename=&subfolder=&type=output` | GET | Returns the image bytes. |
| `/queue`, `/interrupt`, `/ws` | — | queue management / realtime progress (WebSocket; not needed for polling design). |

### Minimal txt2img workflow (API format, node id → node)
```json
{
  "3": { "class_type": "CheckpointLoaderSimple", "inputs": { "ckpt_name": "sd_xl_base_1.0.safetensors" } },
  "4": { "class_type": "CLIPTextEncode", "inputs": { "text": "<positive prompt>", "clip": ["3", 1] } },
  "5": { "class_type": "CLIPTextEncode", "inputs": { "text": "<negative prompt>", "clip": ["3", 1] } },
  "6": { "class_type": "EmptyLatentImage", "inputs": { "width": 1024, "height": 1024, "batch_size": 1 } },
  "7": { "class_type": "KSampler", "inputs": {
      "seed": 12345, "steps": 20, "cfg": 6.0, "sampler_name": "euler", "scheduler": "normal",
      "denoise": 1.0, "model": ["3", 0], "positive": ["4", 0], "negative": ["5", 0], "latent_image": ["6", 0] } },
  "8": { "class_type": "VAEDecode", "inputs": { "samples": ["7", 0], "vae": ["3", 2] } },
  "9": { "class_type": "SaveImage", "inputs": { "filename_prefix": "audionovelify", "images": ["8", 0] } }
}
```
- Width/height should be multiples of 8 (SD latent constraint). Seed `-1` = random.
- **Poll loop:** POST /prompt → get `prompt_id` → poll GET /history/{id} every ~0.5–1s until
  the dict is non-empty → read `outputs.*.images[0]` → GET /view to download bytes.
  Timeout + error surfaces (validation `error`/`node_errors`, empty history at timeout) needed.
- For character consistency locally, add IPAdapter/LoRA nodes to this base workflow (workflow
  becomes user-configurable template; only the 4 text/seed/size nodes get substituted).

### Hosted Civitai-model alternatives
- **fal.ai** and **Replicate** both host Civitai-published checkpoints/LoRAs as hosted APIs
  (queue + webhook or poll pattern, per-image pricing, their own API keys). Good "cloud local-style"
  option without running ComfyUI; API shapes differ per model, so treat as a future third provider.
  [unverified — exact current model list/pricing not fetched]

---

## Part A.3 — Character consistency across scenes

Four mechanisms, in order of leverage:

1. **Canonical visual description block (always-on, both providers).** One frozen paragraph per
   character (hair, eyes, outfit, accessories, art tags) stored in the character profile
   (`CharacterVoiceProfile.VisualDescription`). Every scene prompt embeds the full block for
   each character present, verbatim. Verbatim reuse is what keeps drift down; never paraphrase.
2. **Seed reuse (ComfyUI/local).** Fixed seed per character or per scene + same checkpoint +
   same CFG/steps gives strong reproducibility. Not available on the Gemini lane, so it is a
   local-provider-only knob.
3. **Reference images.**
   - Gemini: generate one "character sheet" portrait per character first, then pass it as an
     `inlineData` reference part on every scene generation ("same character as the reference
     image, new scene: ..."). Best consistency on the hosted lane.
   - ComfyUI: IPAdapter (image-prompt adapter node) or a character LoRA fed through the workflow.
4. **Style lock.** One global style preset string ("high-quality anime light novel
   illustration, ...") identical in every prompt; identical sampler/checkpoint for local.

**Recommended scheme for AudioNovelify:**
- `CharacterVoiceProfile` gains `VisualDescription` (frozen canonical text, user-edited once).
- PromptBuilder always injects each present character's block verbatim + global anime style
  preset + emotion/intensity-driven scene direction.
- Provider-specific: ComfyUi provider pins `Seed` (from request or derived deterministically
  from character+chunk id) for reproducibility; Google provider attaches the character's stored
  reference portrait (optional `ReferenceImagePath`) when present.
- Cache key = hash(prompt + negative + seed + style + provider model) so identical scenes
  (re-renders) are free and stable.

---

## Sources
- https://docs.comfy.org/development/comfyui-server/comms_routes (official ComfyUI routes) — fetched 2026-12-21
- https://docs.comfy.org/development/comfyui-server/api-examples (official API examples) — fetched
- https://ai.google.dev/gemini-api/docs/image-generation (fetch blocked/empty; not used as evidence)
- https://www.aifreeapi.com/en/posts/gemini-image-generation-rest-api (endpoint, headers, request/response shape, cURL) — fetched
- https://www.nanobananai.ai/nano-banana-api (model IDs, pricing, deprecation dates) — fetched; third-party, pricing/model-ID claims marked [unverified] against Google's live pages.
- Note: official Google docs pages could not be fetched directly this session; REST shape is corroborated by the aifreeapi cURL guide and the google-genai SDK source (v1beta models generateContent, `generationConfig.responseModalities`).
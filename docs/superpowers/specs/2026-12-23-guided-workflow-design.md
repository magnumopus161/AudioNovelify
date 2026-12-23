# Guided workflow: script first

## Intent
It is unclear today whether characters or the script come first. Give one standard path
that the screens themselves show. Status: waiting for approval.

## Approaches
- **A. Script first (chosen).** Import, generate, review characters, render, export. One LLM
  pass and the fewest actions; duplicate names are merged afterwards.
- **B. Characters first.** A separate LLM pass extracts the cast, the user confirms it, then
  generates. More consistent names on long books, at the cost of an extra pass and review.

## Goals
1. A step bar on Script, Characters & Voices, Editor and Result:
   `1 Import, 2 Generate script, 3 Review characters, 4 Render, 5 Export`.
   It states each step's status in text, marks the next one and navigates on click.
2. Characters the project already has are passed to the LLM as known names, so it reuses
   them instead of inventing variants. Today this happens only for series projects.
3. Before rendering, warn when characters in the script have no voice, name them, and offer
   to go to step 3 or render with the default voice.
4. After generating, point the user to step 3 and say how many characters are new.

## Non-goals
- A separate cast-extraction pass (approach B).
- Automatic merging of duplicate names. Merging stays the existing alias field.

## Status rules
| Step | Done when |
|---|---|
| Import | the project has source text |
| Generate script | the project has script rows |
| Review characters | every speaker in the script resolves to a voice |
| Render | every row is rendered |
| Export | left to the builder; no stored marker exists today |

## Left to the builder
Where the step bar component lives, its visual style, and whether "Sync from Script" is
removed or renamed (generating already adds speakers).

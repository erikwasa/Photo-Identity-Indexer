---
id: ADR-0016
title: Video captions send up to 24 stills and one text-only combine request
status: accepted
date: 2026-12-21
supersedes: []
superseded_by: []
---

# ADR-0016: Video captions send up to 24 stills and one text-only combine request

## Context

[ADR-0015](ADR-0015-azure-only-caption-service.md) lists what leaves the PC for our Azure caption Container App. For
videos it allowed "up to four stills … with the frame prompt and the same options" and announced a later text-only
combine request. #1052 replaces the four evenly spaced stills with stills picked from the video itself (scene cuts plus
even spacing), captions each one, and combines the captions into one description. That sends more stills per video,
with their own prompts and token limits, so the "what is sent" list in ADR-0015 is out of date.

## Decision

This replaces only the *video captions* item of ADR-0015's "What is sent" list. Everything else in ADR-0015 still holds:
the same service, client, health check, access rule, no remote storage and no fallback.

- **Video stills:** up to **24** stills per video, cut in the enrichment lane from the **SHA-verified playable copy**
  (never the original), one still per request. The count scales with clip length (one per 4 s, at least 1 s apart);
  near-duplicate stills are dropped locally before anything is sent. Each request carries one JPEG still, the versioned
  video-frame prompt, the model name and video-specific bounded options (context and output token limits).
- **Combine request:** one **text-only** request per video (no `images`) with the frame captions in time order, their
  `[m:ss]` times, the versioned combine prompt, a length limit and its own token limits.
- Stills are temporary and deleted after the job. Prompt versions, model and digest are stored with the result in the
  local catalogue only.
- Changing the cap, the prompts or the token limits within these bounds needs no new decision. Sending more than 24
  stills per video, sending audio, or sending anything beyond images, prompts, options and caption text does.

Originals, paths, people, faces, embeddings, GPS, places, dates and catalogue data are still never sent. Face times
from Analysis are used locally only, to choose which still to cut.

## Consequences

### Positive

- Video descriptions follow what happens in the clip instead of four fixed moments.
- The bounds on what leaves the PC are written down again and match the code.

### Negative

- Up to 25 requests per video instead of 4: more data sent to our Azure app and longer runs (a capped clip takes
  minutes). An outage in the middle of a video is more likely to hit a job; it still publishes nothing and counts as one
  attempt (ADR-0015).
- Videos captioned under #1050 are captioned again, so their stills are sent again.

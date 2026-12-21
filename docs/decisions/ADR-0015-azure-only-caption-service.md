---
id: ADR-0015
title: Captioning runs only on our Azure caption Container App, called directly over HTTPS
status: accepted
date: 2026-12-20
supersedes: [ADR-0011]
superseded_by: []
---

# ADR-0015: Captioning runs only on our Azure caption Container App, called directly over HTTPS

> **Amended for video captions by [ADR-0016](ADR-0016-video-story-captions.md) (2026-12-21):** a video now sends up to 24 stills and one text-only combine request; the "up to four stills" item below no longer applies.

## Context

[ADR-0011](ADR-0011-operator-authorized-caption-burst-bridge.md) kept Photo Identity loopback-only and let the operator run a localhost bridge that forwarded caption requests to our Azure Container App running Ollama. Since then, the bridge has become the permanent setup: there is no local Ollama and there is no scenario where captioning runs on this PC. Because of the loopback rule, docs and Settings said "local Ollama" while thumbnails and video frames in fact left the PC. Because every failure was a generic transport error at a loopback address, an outage of the bridge or the app looked like a per-item failure, and video captions used up their attempts while the service was down (#1051).

[ADR-0013](ADR-0013-optional-operator-controlled-remote-compute.md) permits inference on applications and models we operate on Azure and forbids unvetted third-party services. That still holds. Only its "local-first, Azure optional" wording no longer describes captioning.

## Decision

- **Captioning runs only on our operator-controlled Azure Container App** (Ollama with the approved `qwen2.5vl:3b` digest). Photo captions and video caption stills use the same client and the same service. There is no local captioning and **no fallback** to any other endpoint, local or remote.
- **One setting:** `PhotoIdentity:CaptionEnrichment:ServiceUrl` (launcher key `PhotoIdentity__CaptionEnrichment__ServiceUrl`) holds a credential-free **HTTPS origin**. Plain HTTP, credentials, a path, a query or a fragment stops the app at startup. The old `CaptionEnrichment:OllamaBaseUrl` (loopback) is not an alias: if it is still set, startup stops and names the new setting. Without `ServiceUrl`, captioning is *not configured* and nothing is sent.
- **Access:** the Container App ingress allows only the maintainer PC's public IP (source-IP restriction). The app also sends `Authorization: Bearer <token>` when `PhotoIdentity__CaptionEnrichment__ServiceToken` is set. The token comes only from an environment variable or secret store. It is never written to launcher.json (the launcher refuses the key), the repository, logs or error messages. **Today the Container App does not check the token**; the IP rule is the enforced control. Checking it (for example a small auth sidecar in the same Container App, no new Azure service) is a follow-up.
- **Health check before work:** before a photo caption or a video FrameEvidence job is claimed, the app checks `GET /api/tags` and the approved model digest. When the service is unreachable, refuses this PC (401/403), runs another model, or is still starting, captioning **pauses for every item** with a visible reason (`caption-service-unreachable`, `caption-service-unauthorized`, `caption-model-mismatch`, `caption-service-starting`) and **nothing is recorded against a photo or video**. A cold start (the app scaled to zero; 502/503/504 or a slow probe) is waited for for at most five minutes and is never counted as an item failure. The digest is also checked before any image is sent.
- **What is sent**, and nothing else:
  - photo captions: one temporary 480×320 JPEG thumbnail of the durable review proxy, the caption prompt, the model name and bounded generation options;
  - video captions: up to four stills from the SHA-verified playable copy, one per request, with the frame prompt and the same options;
  - a later text-only combine request (no image) is planned and needs no new decision.

  Originals, paths, people, faces, embeddings, GPS, places, dates and catalogue data are never sent.
- **Nothing is kept remotely.** The Container App holds only the model files on its Azure Files share. Requests and replies are not stored, and the returned text is stored only in the local PostgreSQL catalogue.
- **ON/OFF:** captioning is ON when its switches are on (Settings → automatic photo captions; Settings → "Enrich videos in the background" with Video processing on) and the Container App is reachable. It is OFF when those switches are off. With `--min-replicas 0` the app scales to zero when idle and costs nothing then: the health check runs only when a photo or video is waiting, so an idle archive sends nothing. The first waiting item wakes the app, and that cold start is waited for. Photo Identity never starts, stops or scales the app itself.

## Consequences

- The localhost bridge procedure ([azure-caption-burst-bridge.md](../operations/azure-caption-burst-bridge.md)) is historical, and the launcher's `operator.azureOllamaUpstreamUrl` is removed.
- The documentation says plainly that thumbnails and frames leave the PC for our Azure app.
- An outage pauses captioning instead of failing items. A failure in the middle of a video batch still publishes nothing (atomic publication) and counts as one attempt on that job.
- The two experiment CLIs (`video frames selected-one-shot`, `narration evaluate`) take `--caption-service-url` and the same environment token.
- ADR-0013 still governs other remote compute. For captioning, this ADR replaces its "local-first, Azure optional" wording.

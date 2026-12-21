# Approved inference configuration in launcher.json

Photo Identity's maintained Windows installation has one operator-owned
`%LOCALAPPDATA%\PhotoIdentity\launcher.json` (or the explicitly selected
`PHOTOIDENTITY_LAUNCHER_CONFIG`). The launcher is the authority for the
**API environment**. Do not copy hashes from an example blindly: **approve
the specific files and caption model first**. No personal media or secrets
belong in the configuration file or a GitHub PR.

**Captioning runs only on our Azure caption Container App**
([ADR-0015](../decisions/ADR-0015-azure-only-caption-service.md)). There is
no local captioning. Photo caption thumbnails (480×320) and video caption
stills, each with its prompt, **leave this PC** over HTTPS to that app, and
for each video one text-only request with those stills' captions (no image)
combines them into the video's description; nothing is kept there. The app calls it directly. The old localhost bridge
and `CaptionEnrichment__OllamaBaseUrl` are retired: if that setting is still
present, the app refuses to start and names `CaptionEnrichment__ServiceUrl`.

## Moving from the bridge (one time)

1. In `launcher.json`, replace `PhotoIdentity__CaptionEnrichment__OllamaBaseUrl`
   with `"PhotoIdentity__CaptionEnrichment__ServiceUrl": "https://<container-app-fqdn>/"`
   and delete the top-level `operator` object (`azureOllamaUpstreamUrl` is no
   longer read).
2. Optional token: set it as a **user environment variable**, never in
   launcher.json (the launcher refuses the key):
   `[Environment]::SetEnvironmentVariable("PhotoIdentity__CaptionEnrichment__ServiceToken", "<token>", "User")`.
   The Container App does not check it yet; the ingress source-IP rule is the
   enforced control (ADR-0015).
3. Stop the old bridge script; it is no longer used.
4. Validate, then restart Photo Identity:

   ```powershell
   .\Start-PhotoIdentity.ps1 -ValidateConfigurationOnly
   $verified = .\scripts\ops\Get-PhotoIdentityApprovedInference.ps1 -VerifyOllama
   $verified.OllamaVerified   # True: /api/tags answered with the approved digest
   ```

5. **Settings → Automatic photo captions → Caption service** shows *ready*.

## Turning captioning on and off; scale to zero

- **On:** Settings → enable automatic photo captions; for videos, turn on
  Video processing and "Enrich videos in the background".
- **Off:** turn those switches off. Nothing is sent while they are off.
- **Scale to zero (no idle cost):** run this from the Azure management PC.
  Photo Identity never scales the app itself.

  ```powershell
  az containerapp update -n <app> -g <resource-group> --min-replicas 0 --max-replicas 1
  ```

  The health check runs only when a photo or video is waiting for a caption
  (photos: with `ApprovedModelSha256` set), so an idle archive sends nothing
  and the app can scale to zero. The first waiting item wakes it. The app waits up
  to five minutes for that cold start (*caption service is starting*), and it
  never counts as an item failure. To keep it warm during a backlog, use
  `--min-replicas 1`.
- **When it is down:** if the service is unreachable, refuses this PC (for
  example the PC's public IP changed), runs another model or is still
  starting, captioning pauses for every photo and video. The reason shows in
  Settings and on the Archive page (`caption-service-unreachable`,
  `caption-service-unauthorized`, `caption-model-mismatch`,
  `caption-service-starting`), nothing is recorded against any item, and
  captioning resumes by itself when the check passes. For 403, update the
  ingress IP allow rule first (`az containerapp ingress access-restriction set ...`).

## Historical: bridge configuration accepted 2026-11-02

> Historical record from the bridge period (ADR-0011, superseded by ADR-0015).
> The loopback port and `operator.azureOllamaUpstreamUrl` below are no longer
> used; the approved digests are still current.

The maintainer reports that the **current private** `launcher.json` is configured
for a **separately started, operator-controlled Azure Ollama bridge listening
on `http://127.0.0.1:11434/`**. Port 11434 is the *bridge*, **not a local
Ollama model installation**; the bridge forwards to the operator-selected
`operator.azureOllamaUpstreamUrl`. The prior Azure 403/RBAC problem was
resolved by the operator. The upstream address, bridge authorization and
service lifecycle remain operator responsibilities; the launcher does not
start or scale Azure.

| Check | Maintainer observation | Evidence scope |
| --- | --- | --- |
| `Start-PhotoIdentity.ps1 -ConfigurationPath $launcherPath -ValidateConfigurationOnly` | **Passed**, `catalogueProvider: postgresql` | Configuration parsing/validation; does not start the app |
| `Get-PhotoIdentityApprovedInference.ps1 -ConfigurationPath $launcherPath` | **Completed without error** | Actual on-disk CLIP model, vocabulary and merges matched launcher SHA-256 pins |
| `GET http://127.0.0.1:11434/api/version` and `/api/tags` | **Responded**; model `qwen2.5vl:3b`, digest matched approval | The operator identified the port's listener as the Azure bridge, not locally installed Ollama |
| `Get-PhotoIdentityApprovedInference.ps1 -ConfigurationPath $launcherPath -VerifyOllama` | **`OllamaVerified = True`** | Live loopback model inventory and approved digest check; not itself an inference request |
| Photo Identity caption generation and persistence | **Passed, maintainer-reported in a separate chat** | One end-to-end photo-caption write with the same launcher settings; no private photo, SQL row or transcript is checked into Git |

Approved identities observed for this deployment:

- CLIP ONNX SHA-256: `42b5dac8f0a73e45b1626ae7a69b41a4bc111c6fe1edafcceda8c2a5506dc6db`
- CLIP vocabulary SHA-256: `5047b556ce86ccaf6aa22b3ffccfc52d391ea4accdab9c2f2407da5b742d4363`
- CLIP merges SHA-256: `9fd691f7c8039210e0fced15865466c65820d09b63988b0174bfe25de299051a`
- Ollama `qwen2.5vl:3b` SHA-256: `fb90415cde1ef08aa669ae74b082d49b158729b6db1ab183c941417d507e71a1`; context `1024`, timeout `600` seconds.

**Result:** Configuration preflight, live approved-model identity and a
production caption-persistence smoke test are accepted on the maintained
Windows host. No further configuration change is needed while this bridge
continues to listen on port 11434 and the approved model remains unchanged.
This is operator-reported deployment evidence, **not** a claim of CI
execution, ongoing Azure availability, full backlog quality coverage,
restart/recovery acceptance or any WI-0190 video-frame acceptance.
Automatic caption enablement/language remains governed by PostgreSQL
application settings.

For a repeat check from the repository root:

```powershell
$launcherPath = Join-Path $env:LOCALAPPDATA "PhotoIdentity\launcher.json"
.\Start-PhotoIdentity.ps1 -ConfigurationPath $launcherPath -ValidateConfigurationOnly
$verified = .\scripts\ops\Get-PhotoIdentityApprovedInference.ps1 -ConfigurationPath $launcherPath -VerifyOllama
$verified.OllamaVerified   # Expected: True while the approved bridge is running
```

The configured loopback origin proves only the API-to-bridge hop; the
bridge forwards caption thumbnails to the operator-controlled Azure
infrastructure. **Do not interpret a loopback URL as local-only processing.**
Do not copy the maintainer's remote URL, private paths or personal media
into repository examples.

## Settings reference

| Setting | Consumer and boundary |
| --- | --- |
| `PhotoIdentity__CaptionEnrichment__ServiceUrl` | Azure caption Container App origin. HTTPS, no credentials, path, query or fragment. Read by the API (photo and video captions). The two experiment CLIs take the same value as `--caption-service-url`. |
| `PhotoIdentity__CaptionEnrichment__ServiceToken` | **Environment variable only**, never launcher.json. Sent as `Authorization: Bearer`. Never logged. |
| `PhotoIdentity__CaptionEnrichment__Model` | Caption model name (`qwen2.5vl:3b`). |
| `PhotoIdentity__CaptionEnrichment__ApprovedModelSha256` | Approved digest. Checked against `/api/tags` before any photo or video caption work is claimed and before any image is sent. Required for video captions. |
| `PhotoIdentity__CaptionEnrichment__ContextTokens`, `TimeoutSeconds` | Photo caption bounds (256–32768; 30–1800). Video captions have their own fixed limits: 2048 context / 80 output tokens per still, 3072 / 220 for the combine request. |
| `PhotoIdentity__SemanticSearch__ModelDirectory`, `ModelSha256`, `VocabularySha256`, `MergesSha256` | Local CLIP model and pins; checked before CLIP initializes. |
| FFmpeg/FFprobe paths and hashes | Use `Get-PhotoIdentityApprovedVideoTools.ps1`. |
| Caption enabled/language | PostgreSQL application settings from the UI; not in the launcher. |
| PostgreSQL passwords, Azure keys, storage credentials | Never in launcher.json; the launcher keeps only the PostgreSQL environment-variable *name*. |
| Azure resource group, app name, replicas, ingress ACL, public IP | Azure management state on its own machine; not read by Photo Identity. |

## Example fragment (replace placeholders with reviewed values)

```json
{
  "settings": {
    "PhotoIdentity__SemanticSearch__ModelDirectory": "%LOCALAPPDATA%\\PhotoIdentity\\Models\\WI-0126\\clip-vit-base-patch32-b318363",
    "PhotoIdentity__SemanticSearch__ModelSha256": "42b5dac8f0a73e45b1626ae7a69b41a4bc111c6fe1edafcceda8c2a5506dc6db",
    "PhotoIdentity__SemanticSearch__VocabularySha256": "<reviewed 64-character lowercase SHA-256>",
    "PhotoIdentity__SemanticSearch__MergesSha256": "<reviewed 64-character lowercase SHA-256>",
    "PhotoIdentity__CaptionEnrichment__ServiceUrl": "https://<container-app-fqdn>/",
    "PhotoIdentity__CaptionEnrichment__Model": "qwen2.5vl:3b",
    "PhotoIdentity__CaptionEnrichment__ApprovedModelSha256": "fb90415cde1ef08aa669ae74b082d49b158729b6db1ab183c941417d507e71a1",
    "PhotoIdentity__CaptionEnrichment__ContextTokens": "1024",
    "PhotoIdentity__CaptionEnrichment__TimeoutSeconds": "600"
  }
}
```

Add these to your existing `settings` object; keep the PostgreSQL reference,
video tool pins and archive settings. Angle-bracket placeholders fail
validation until replaced.

## PowerShell and CLI usage

```powershell
$inference = .\scripts\ops\Get-PhotoIdentityApprovedInference.ps1
# Offline: verifies the CLIP files against their pins and the caption settings' shape.

$inference = .\scripts\ops\Get-PhotoIdentityApprovedInference.ps1 -VerifyOllama
# GET /api/tags on the caption service (bearer token from the environment, if set);
# checks the approved digest. No image, video or caption is sent.

# For an explicitly selected, already-authorized video frame job:
# "--clip-model", $inference.ClipModelPath, "--clip-model-sha256", $inference.ClipModelSha256
# "--clip-vocab", $inference.ClipVocabularyPath, "--clip-merges", $inference.ClipMergesPath
# "--ollama-model", $inference.OllamaModel, "--ollama-sha256", $inference.OllamaSha256
# "--caption-service-url", $inference.CaptionServiceUrl
```

The helper never sets environment variables, starts or scales Azure,
hydrates online-only media or downloads models.

## Checks

- Negative launcher cases with synthetic configuration (no PostgreSQL, Azure
  or media): `.\tests\PowerShell\inference-launcher.tests.ps1`.
- Caption service behaviour against an in-memory HTTPS fake:
  `dotnet test tests/PhotoIdentity.Integration.Tests --filter "FullyQualifiedName~CaptionServiceTests|FullyQualifiedName~OllamaVisionCaptionClientTests|FullyQualifiedName~VideoEnrichmentLaneTests"`.

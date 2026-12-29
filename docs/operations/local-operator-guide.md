# Local operator guide

> For CLIP and caption settings, use [approved inference configuration](approved-inference-configuration.md). Existing PostgreSQL app settings remain their own authority.

This is the authoritative local operating path for Photo Identity Indexer on Windows. It distinguishes the current permanent-archive workflow from retained historical migration/evaluation evidence.

**Captioning runs only on our Azure caption Container App** ([ADR-0015](../decisions/ADR-0015-azure-only-caption-service.md)); there is no local captioning. Photo Identity calls it directly over HTTPS at `PhotoIdentity:CaptionEnrichment:ServiceUrl`. Photo caption thumbnails and video caption stills, each with its prompt, leave this PC for that app, and so does the caption text of each video's stills (one text-only request that combines them into the video's description); nothing is kept there. Before any caption work is claimed, the app checks the service and the approved model digest. If the check fails, captioning pauses for every item with a visible reason and records nothing against any photo or video. See [turning captioning on and off; scale to zero](approved-inference-configuration.md#turning-captioning-on-and-off-scale-to-zero). Everything else in this guide (analysis, faces, CLIP search, places, posters) runs locally.

## Current catalogue authority

PostgreSQL is the single supported and authoritative catalogue. `/health` must report `catalogueProvider: postgresql`.

The pre-cutover catalogue backup from WI-0102 may be kept as history, but current binaries do not open it. Do not configure a catalogue provider or a database path. See [PostgreSQL catalogue migration and cutover](../archive/operations/postgresql-catalogue-cutover.md) for the historical record.

Check the project's GitHub Issues before treating a planned feature as available.

## Trust and privacy boundary

- Keep personal photos, PostgreSQL data, crops, embeddings, proxies and private reports outside the repository.
- Keep PostgreSQL data and backups on local/private storage, not a synchronised cloud folder.
- Treat the Windows computer as the trusted control plane.
- Original photos are read-only inputs.
- The browser application is unauthenticated. Prefer localhost; use another device only on a trusted private network with narrow firewall scope.
- Personal OneDrive is accessed through the Windows sync client, not Microsoft Graph.

## 1. Build and verify the application

From the repository root:

```powershell
./build.ps1
./test.ps1
./scripts/ops/verify-local.ps1 -InstallModels
./models/install-models.ps1 -Id centerface-2019-fp32
```

`verify-review.ps1` needs a throwaway PostgreSQL server. Never give it the production connection. Start a container for it and remove it afterwards:

```powershell
podman run -d --name photoidentity-review-test -e POSTGRES_PASSWORD=throwaway -p 55432:5432 docker.io/library/postgres:18
podman exec photoidentity-review-test pg_isready -h 127.0.0.1   # repeat until it accepts connections
./scripts/ops/verify-review.ps1 -Mode Smoke -Configuration Release -PostgresAdminConnectionString `
  "Host=127.0.0.1;Port=55432;Database=postgres;Username=postgres;Password=throwaway;SSL Mode=Disable;GSS Encryption Mode=Disable;Pooling=false"
podman rm -f -v photoidentity-review-test
```

PostgreSQL-specific live acceptance starts and removes its own disposable container:

```powershell
./scripts/db/verify-postgres.ps1
```

The permanent archive analysis profile is governed separately from generic evaluation defaults. Use the currently accepted values recorded by the bounded archive/detector work items rather than inventing production settings.

## 2. Choose permanent local paths

Use local non-OneDrive paths for governed application artefacts such as model/analysis output, review proxies and backups. PostgreSQL catalogue storage is owned by the configured local PostgreSQL service.

Example layout:

```powershell
$root = "C:\PhotoIdentity"
$analysis = Join-Path $root "analysis"
$proxies = Join-Path $root "review-proxies"
$publish = Join-Path $root "app"
$backups = Join-Path $root "backups"

New-Item -ItemType Directory -Force -Path $root,$analysis,$proxies,$backups | Out-Null
```

The actual Personal OneDrive archive root and PostgreSQL connection string are private configuration and must not be committed to Git.

## 3. Configure PostgreSQL and bounded archive storage

The API host requires `PhotoIdentity:Postgres:ConnectionString`. For normal packaged use, the launcher stores only the **name** of the environment variable containing that connection string; the secret itself must not be stored in launcher JSON.

Archive operation also uses the accepted analysis/proxy/hydration settings. Environment-variable examples include:

```powershell
$env:PhotoIdentity__ArchiveAnalysisOutputRoot = $analysis
$env:PhotoIdentity__ReviewProxyRoot = $proxies
$env:PhotoIdentity__ReviewProxyProfileId = "<accepted-profile-id>"
$env:PhotoIdentity__ReviewProxyMaximumLongEdge = "<accepted-max-edge>"
$env:PhotoIdentity__ReviewProxyJpegQuality = "<accepted-jpeg-quality>"
$env:PhotoIdentity__ArchiveHydration__MinimumFreeSpaceReserveBytes = "<accepted-reserve>"
$env:PhotoIdentity__ArchiveHydration__MaximumManagedHydrationBytes = "<accepted-budget>"
$env:PhotoIdentity__ArchiveHydration__MaximumConcurrentOperations = "<accepted-concurrency>"
```

Do not invent production values. Use values accepted through [bounded archive acceptance](../archive/operations/bounded-archive-acceptance.md). See [review-proxy serving and bounded originals](review-proxy-serving.md) for exact semantics.

PostgreSQL is unconditional: `PhotoIdentity__CatalogueProvider` and `PhotoIdentity__DatabasePath` are obsolete settings and are rejected by the packaged launcher.

## 4. Install and run the Windows application

Normal operation uses the self-contained `win-x64` operator package. Build it with:

```powershell
./scripts/install/Package-PhotoIdentity.ps1 -Configuration Release
```

The default ZIP is:

```text
.artifacts\packages\PhotoIdentity-win-x64.zip
```

Extract the complete ZIP to a local code-only folder such as `C:\Apps\PhotoIdentity-<version>`, then start:

```text
PhotoIdentity.cmd
```

The launcher:

- accepts only a loopback HTTP URL such as `http://127.0.0.1:5080`;
- opens the browser only after `/health` reports the application ready;
- reuses an already healthy Photo Identity instance instead of starting a duplicate;
- refuses to start when the configured port is occupied by another process;
- stops the running instance gracefully with `Stop-PhotoIdentity.cmd` / `Start-PhotoIdentity.ps1 -Stop` (archive advancement is paused first and resumed by the next start);
- resolves the private PostgreSQL connection string from the configured environment-variable name; and
- writes startup stdout/stderr logs under `%LOCALAPPDATA%\PhotoIdentity\launcher-logs` when troubleshooting is needed.

The package directory contains replaceable application code only. Keep PostgreSQL data, analysis output, proxies, launcher configuration and backups outside it. See [Windows operator package](windows-package.md) for the complete package/update procedure.

Manual framework-dependent publishing remains available for development and diagnostics:

```powershell
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue

dotnet publish `
  .\src\PhotoIdentity.Api\PhotoIdentity.Api.csproj `
  --configuration Release `
  --output $publish
```

## 5. Configure and synchronize permanent archive coverage

Choose the archive root and included folders in **Settings → Archive coverage** (first-time setup and later edits). The **Archive** page only shows progress: when the archive is not set up it links to Settings. It has **Sync included folders**, **Advance archive** and **Pause archive**, the advancement status, a collapsed **Folder status** section whose header shows one summary line (photos · videos · analyzed · pending · online-only · need attention, leaving out zero parts; analyzed, pending and "need attention" count photos and videos together; "need attention" counts failed, needs verification, first verification and availability issues), a **Videos** section, and the **Items** drill-down. Expand Folder status for the per-folder table (separate Photos and Videos counts; the other columns count both) and the detector, embedder and profile hash.

**Watching video progress (#1032):** the **Videos** section on the Archive page shows whether video processing is on (when it is off it says so and links to Settings), the video queue counts (pending, processing, completed, failed, cancelled, recovery needed), the latest video step and last video outcome in plain words, and the background enrichment lane's state (off, idle, working on a relative path, or waiting with a reason) with how many videos still have steps due or a failed step (for example "No eligible video left"). **Recent videos** lists the video being processed now and the last 10 videos with job activity, one row per video: its relative path (opens the video's details page), the step markers inspected · playable · faces · poster · captions · location (hover for done, not done, skipped or failed with the reason code), the current job's state and progress (a running job first, then a failed or cancelled one), and **Retry** for a failed or cancelled job. Above it, **Failed enrichment steps** lists every video whose poster or location step failed (the newest 50), with the failure code, the attempt and **Retry poster** / **Retry location**, whether or not the video has recent job activity. Excluded and deleted videos are not listed. The section keeps updating by itself for as long as the page is open: about every 2 seconds while archive work, a video job or the background lane is working, and about every 20 seconds when idle, so work that starts in the background shows up without a reload. After a lost connection it keeps trying and catches up when the server answers again. It is served by the read-only `GET /api/video-processing/status`, which returns only relative paths, states, dates, counts and failure codes. **Settings → Video processing** keeps only the video configuration.
**Items (#1031)** lists photos and videos. Filter by **Type** (All / Photos / Videos), folder, availability, source verification and analysis; all filters stay in the URL. Each row shows its type. **View** opens the photo page for a photo and the video details page for a video. For a video, **Analysis** covers all work that needs the original file locally: inspection, the playable copy and faces. It is Analyzed when each of these is done or skipped for a reason that never changes (unsupported, a colour that cannot be converted, or over the size or duration limit), and Failed when any of them failed; the latest error shows which (for example `playable: attempt-limit`). Not ready, Missing and Pending follow the photo rules; an online-only video that is not done yet is Pending, and so are HLG videos and 8-bit videos without colour marking until they have a playable copy and faces. **Sync included folders** records whether each catalogued video is local, online-only or missing from its file attributes, without opening or downloading it; a video that no Sync has checked shows **Unknown** (#1067). Posters and caption stills (made from the playable copy) and location (from stored metadata) are not part of Analysis. Video rows show them as small step markers. Excluded videos are not listed or counted. **Archive lifecycle → Removed** still lists photos only.
Expanding coverage keeps one permanent archive source identity. A broader included parent can subsume previously listed children without creating another source authority.

Synchronization revisits included coverage for new, changed, missing and newly available files while avoiding repeated unchanged exact-profile work. Browser-triggered long-running synchronization is server-owned and durable; see [Archive background synchronization](archive-background-sync.md).

## 6. Advance the archive

Use **Advance archive** in the Archive page for the bounded permanent workflow. It coordinates source verification, managed OneDrive hydration, governed analysis, durable proxy generation and release/retry behavior through PostgreSQL.

Important distinctions:

- OneDrive availability and source verification are separate states.
- Metadata changes can require verification but never establish an immutable revision by themselves.
- Authoritative SHA-256 bytes establish or reselect revisions.
- First-time online-only sources may need temporary bounded hydration before their first revision exists.
- Ordinary collection browsing uses proxies and must not hydrate originals.
- Explicit original viewing uses the separate hydrate/status/view/release lifecycle.
- **Video faces (#971):** when the video step has no proxy to make, it suggests faces for one video. Videos whose original is local come first. With **Settings → Video processing → Include online-only videos** on, it also downloads an online-only video for this, one at a time and within the managed download limits, and makes it online-only again afterwards (#1067). A download that times out or is interrupted stays app-managed: if OneDrive finishes it later, a later Advance archive uses it and then makes it online-only again. When a video is downloaded for its playable version, faces use the same download. Videos that were already local, or that you pinned, are never made online-only. The step stops waiting for a download after 5 minutes and starts no face job. With the setting off nothing is downloaded; when only online-only videos are left, the Archive page says how many and names the setting. The step needs the configured FFmpeg and the YuNet and SFace models (`./models/install-models.ps1`). If a video is waiting for faces but the models are missing, the Archive video step reports `video-faces-models-missing` (or `video-faces-not-configured` when the analysis repository root/model directory can't be resolved) instead of `no-eligible-video`, the API logs one warning when this is first seen, and the Archive page's **Videos** section shows a message with the install command `./models/install-models.ps1 -Id yunet-2023mar-fp32,sface-2021dec-fp32`. Proxy work continues meanwhile. It reads up to 64 frames (one per second, at least 8), keeps only the faces to review, and gives each up to three suggested names. Open them from the video's **Faces** review, which is on whenever the video library is. On **Videos**, the header shows how many videos have faces to review, each such card links to them ("N faces to review"), and the **Faces to review** filter lists only those videos. The filters are kept in the page address, so they are still set after Back, "Back to videos" and a review. The **Faces** page shows a closeup of every face at once, with its suggested names, a person search, Unknown face, Not a face and Cannot tell ready to use (#1068). The faces step cuts each closeup from the original's full-size frame and saves it with the face (#1076), in `video-face-closeups` in the private video cache (`PhotoIdentity:VideoProcessing:CacheRoot`). Opening the page never opens or downloads the original, so online-only videos work too. For videos whose faces were found earlier, or whose closeup files are gone, Advance archive saves the closeups after the faces step, one video at a time. This reads the original again, and downloads it only with **Include online-only videos** on; faces, decisions, tags and suggestions are not changed. The Archive video step then reports `video-closeups-saved`, or `video-closeups-failed` for a video that is not tried again until the app restarts. Until a closeup is saved, or if its file is missing or damaged, the page cuts one from the playable version, which can look blurry. Faces that are small or blurred in the original stay so. Excluding a video removes its closeups. If a closeup can't be shown, the card says so: use **Play video from here** and decide anyway. **Next video with faces** opens the next video that has faces to review, whichever filters are set, and says when there are none left. A face counts as reviewed once it has any decision (Confirm, Unknown, Not a face or Cannot tell); clearing the decision puts it back. Nothing is assigned until you confirm it. **Confirming a person tags them on the video (#1055)** straight away; the notice says they were tagged, or that they already were (by hand or from another face), and no duplicate is made. Changing the decision to another person, Unknown face, Not a face or Cannot tell, or clearing it, removes the tag only when this face added it and no other confirmed face of the video still supports it. A tag you added or edited by hand on the video details page is never removed.
- **GPS for videos inspected earlier (#1078):** some cameras write GPS in a form that older versions refused, so those videos were saved without GPS. When the video step has no playable version, inspection or faces left to do, it reads each inspected video without GPS **once** and fills in only the missing GPS; other facts, a manual Place and the Place history are not changed. A video without GPS in the file is marked as checked and is not read or downloaded again for this. Online-only videos follow the same rules as video faces: only with **Include online-only videos** on, within the managed download limits, and made online-only again afterwards; a download for a playable version or faces is used for GPS too. If a check fails (the file changed, or the download timed out) nothing is saved, and it is tried again after the app restarts, which can download an online-only video again. A video that cannot be downloaded now (for example because it is pinned) is tried again on a later Advance archive, after the others. The location step below then looks up the Place. Take a database backup before starting this version for the first time: it updates the database at startup, and the first Advance archive then updates many videos.
- **Retrying face jobs that failed before #1035:** before that fix, every face job started by the Archive run failed when it saved its faces (`lastAttemptFailure` stage `publication`, `not-committed`; the job ends `failed` with `attempt-limit`). Failed jobs are not picked up again automatically. Open **Archive → Videos → Recent videos** and press **Retry** on each failed video (a video's failed job is shown before its later finished ones; only the 11 most recent videos are listed, so retry older ones with `POST /api/video-processing/jobs/{id}/retry`, finding the IDs with the CLI `video jobs status`, which lists the 20 most recent jobs), then run **Advance archive**. The next face step reuses the retried job and should report `video-faces-published`.
- **Video details page (#1069):** shows the poster, or plays the playable version in the same place, next to the facts, **What happens**, the processing steps and the edits for recording time, place and people. It says so when there is no poster or playable version; the original is never opened or downloaded. Facts the catalogue doesn't have are collected on one "Not known" line, and longer explanations are tooltips on the headings. To add a person, type part of the name and pick a match with the mouse, or with the arrow keys and Enter. Whether an edit was saved is shown in the panel you edited. You can edit while the video plays. **Next video** follows the order and filters of **Videos**, and is disabled on the last one.
- **Video processing steps (#1025):** a video's details page has a **Processing** section. It lists these steps: added to catalogue, inspected, playable version, poster, faces, captions and location. Each step shows its date in local time, or says not done yet, skipped (with a reason code such as `online-only`, `unavailable`, `unsupported` or `not-sdr`), or failed with the job's failure code (for example `attempt-limit`). A video over 256 MB or 10 minutes says so (`too-large`, `too-long`), also when it is online-only; a video whose duration could not be read shows the 10-minute reason too. `not-sdr` means the colour cannot be converted to a standard copy: PQ/HDR10, Dolby-Vision-only or another transfer. HLG phone videos and 8-bit videos without colour marking are converted (#1037). Faces shows how many faces were found, or "no faces in the checked frames". Location says when there is no GPS in the video and when the place was set manually. Library cards show the same states as small markers for playable, faces, captions and location. Skip reasons are not stored: they are worked out from the catalogue rows each time the page is read. The page only reads catalogue rows.

**Background video enrichment (#1033):** turn on **Settings → Video processing → Enrich videos in the background** (off by default). It replaces the old "Automatically create a poster for newly processed videos" setting, which is not carried over, and Advance archive no longer makes posters itself. A background lane starts with the app and, one video at a time, fills in what Analysis does not, whether or not faces are done:

- **Poster** from the SHA-verified playable copy (profile `wi0211-proxy-still-v1`). This also backfills older videos. It needs the configured FFmpeg/FFprobe paths and digests. The first moment tried is about 20 % into the video; if it is too dark, four other fixed moments are tried (50, 80, 35 and 65 %) and the first bright enough one is used. If all are too dark, the brightest is used. A very short clip gets a poster from the frames it has. All attempts share one time limit (60 s for making the picture, 90 s for the whole step). A failure is stored with one of these codes, and the Archive page and the video's details page show it in plain words (#1077): `playable-damaged` (the file no longer matches what was published), `input-check-failed`, `no-frame`, `output-check-failed`, `destination-exists` (an unregistered file is in the way; it is never overwritten), `timeout`, `proxy-unavailable` (a needed file could not be read or written), `not-current` and `worker-error`. `invalid-output` is from before #1077: press **Retry** once for those videos.
- **Caption stills and the video description (#1052)** from the same playable copy. How stills are picked: FFmpeg's scene-change score (threshold 0.30) on the SHA-verified playable copy finds scene cuts; each scene gets a still from its middle, and evenly spaced stills fill the rest, so a long single-shot clip is still covered. The number of stills scales with the clip: one per 4 s, at least 1 s apart, at most **24** (a 10 s clip gets 3, a 1-minute clip 15, 96 s or more 24; a clip under 2 s gets 1). Face times from Analysis, if any, only move a still to a nearby face frame in the same scene; videos without faces are handled the same way. Each still is cut in the enrichment lane and embedded with the local CLIP model of semantic search (`PhotoIdentity:SemanticSearch:ModelDirectory` and `ModelSha256`); a still nearly identical to the previous kept one (CLIP cosine ≥ 0.97) is dropped. Each kept still is captioned by the Azure caption service that photo captions use (`PhotoIdentity:CaptionEnrichment:ServiceUrl`, `Model` and `ApprovedModelSha256`; ADR-0015) with the video-frame prompt `video-frame-visible-v2` (what is visible: people, actions, objects, setting; no guesses about before or after). Then one **text-only** request (prompt `video-story-combine-v1`, no image) combines those captions, in time order with their times, into one short paragraph of what happens; it may mention only what the captions say. What leaves this PC per video: up to 24 stills, each with the frame prompt, then the caption text only. That is at most 25 requests (a 30 s clip: about 8 + 1), roughly 1–5 minutes per video. Stills are never kept: they exist only in a temporary folder that is removed after each attempt, also after a failure. The description is shown under **What happens** on the video's details page and is searched by video search with the frame captions. The frame captions, the description, both prompt versions, the model and its digest are stored together in one step, or nothing is stored. Videos captioned before #1052 (four separate stills, no description) are captioned again by the lane; their older rows stay but are no longer shown. Before a video's caption job is claimed, the service and its model digest are checked. While it is unreachable, refuses this PC, runs another model or is still starting, captions pause for every video for a minute at a time with the reason (for example `caption-service-unreachable`), and no job, attempt or failure is recorded. It runs as the same FrameEvidence job as the selected-frame CLI, so it also needs **Video processing** turned on and no other video job running. A job whose lease has expired (left behind by a crash or restart) does not count: claiming the caption job recovers it, also while Advance archive is paused. Otherwise, or when their setup needs attention, captions wait (`captions-not-ready`) for five minutes while the other steps go on. A single video whose job is refused (for example, a OneDrive release is pending) is skipped for an hour without holding up the others. A batch is published only when every kept still is captioned and the description is combined, so a timeout or partial output publishes nothing. A failed attempt logs `Video captions failed` with a reason, stage and failure class (fixed labels, never paths or tool output). Saving the video settings while video processing is already on does not interrupt a running caption job; turning it off or pausing it does. This also applies to unticking **Enrich videos in the background**: no new video is started, but a caption job that is already running finishes, so it can keep sending that video's stills to the Azure caption service (at most 24 stills, within the 20-minute limit below). To stop it sooner, turn off or pause **Video processing**; the running job checks for that every 10 seconds. A video's caption job may take up to 20 minutes, of which scene detection at most 8. Without those models configured the step does not run. Originals larger than 1 GiB, clips outside 0.2 s–1 h and playable copies over 256 MiB are left without captions.
- **Location** from GPS already stored in the catalogue, with the same rules as **Look up Place from GPS**: a manual Place is never overridden, and new coordinates are not added to the shared place cache. It needs place lookup (GeoNames) configured.

Candidates are current, non-excluded, non-deleted videos that have a playable copy; they do not wait for faces (#1067). The lane **never opens, hydrates or downloads an original**, so a video whose original is online-only is still enriched. It waits while photo analysis runs and does not need Advance archive. A failed step is recorded with a code (shown in the step markers and on the Archive page) and does not block the other steps. It is retried after an hour, up to three attempts, then stays failed until you press **Retry** under **Archive → Videos → Failed enrichment steps**. A machine problem (missing or unapproved FFmpeg, an unusable poster or cache folder, or too little free disk space) is not recorded against any video: the lane shows *waiting* (`video-tools-not-ready`), pauses posters for five minutes and keeps looking up locations meanwhile. Likewise, when GeoNames asks the lane to back off, locations pause for 15 minutes while posters go on. A caption failure is kept on its FrameEvidence job instead: it is retried twice automatically, then shows as a failed job under **Archive → Videos → Recent videos** with the usual **Retry**.

## 7. Review, collections and metadata

Use the browser application for canonical review/identity decisions, people maintenance, Smart/Creative Collections, metadata/Places, archive review and slideshows. The browser/runtime shares one PostgreSQL catalogue; there is no provider-specific alternative path.

Normal thumbnails/previews are served from durable review proxies when configured. Request authoritative full-resolution content only through the explicit original lifecycle so immutable revision checks and managed hydration/release accounting remain enforced.

## 8. CLI engineering/evaluation operations

The CLI remains available for supported PostgreSQL-backed and provider-neutral engineering tasks. Current help is authoritative:

```powershell
dotnet run --project src/PhotoIdentity.Cli -- --help
```

Catalogue commands that require a database use a PostgreSQL connection string from an explicitly named environment variable. `bundle process` is database-free.

[Video maintenance commands](video-maintenance-commands.md) covers the commands that repair or clean up proxies, posters, temporary video files and missing video metadata.

## 9. Back up and restore

Use [PostgreSQL production operations](postgresql-operations.md) for routine logical backup, isolated restore verification, restart and upgrade procedures.

The accepted historical migration/rollback rehearsal remains documented in [PostgreSQL catalogue migration and cutover](../archive/operations/postgresql-catalogue-cutover.md).
## Readiness and specialized references

Do not call a planned feature available merely because an old pilot/runbook describes it. Work-item status lives in GitHub Issues. Use the [documentation index](../index.md) for current runbooks; completed experiment and migration evidence is under [`docs/archive/`](../archive/).

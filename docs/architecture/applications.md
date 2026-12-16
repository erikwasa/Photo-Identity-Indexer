# Applications

Photo Identity Indexer is one modular system with several executable entry points. The Windows computer can run the complete local workflow; optional portable processing uses the same neutral bundle contracts.

## `PhotoIdentity.Cli`

The PowerShell-oriented command-line application for repeatable local operations:

- run PostgreSQL-backed catalogue workflows such as detector rollout, metadata enrichment and bounded evaluation experiments;
- measure archive proxy profiles without catalogue writes;
- decode and inspect media with the governed imaging/recognition stack;
- process portable job bundles without database access;
- run video ingest, proxy, poster, frame and face commands; and
- report deterministic command results and failures.

Catalogue commands use PostgreSQL, the only supported catalogue.

The CLI orchestrates work. Long-running image decoding and inference are performed through application and adapter services rather than embedded in documentation-only scripts.

## `PhotoIdentity.Worker`

A processing library, not a separate running application: its own executable is a placeholder. It contains:

- archive sync and analysis, which `Api` runs in-process. This code uses the OneDrive source adapter and reaches the catalogue only through `Core` repository interfaces;
- detector rollout processing, used by `Cli`; and
- portable bundle processing, used by the `Cli` `bundle` command. It validates manifests, checksums and exact model revisions, detects, aligns and embeds faces, and writes a checksummed result bundle.

The bundle path does not connect to OneDrive, open the catalogue, or receive people and human review history.

## `PhotoIdentity.VideoProcessing`

A host library that both `Api` and `Cli` reference. It contains the video code that production processing uses:

- FFprobe and ExifTool metadata, and the inspection record saved for each revision;
- proxy encoding profiles, the encoding adapter and output validation;
- posters made from published proxies, and native face-crop rendering; and
- the coordinator that runs one leased video job.

It uses the PostgreSQL, OneDrive and OpenCV adapters directly, so it is not a feature module ([ADR-0014](../decisions/ADR-0014-target-module-layout.md)). Commands and their options stay in `Cli`, as does the frame- and face-evidence code that only commands use.

## `PhotoIdentity.Api`

The ASP.NET Core host for the trusted local application boundary.

It provides endpoints for:

- review queues and progress;
- face crops and photo previews;
- people, assignment, rejection, undo, rename and merge operations;
- audit and person-maintenance views;
- exact-model suggestion filters;
- collection-ready photo queries;
- bounded collection thumbnails and original-content streaming;
- the versioned neutral collection manifest;
- photo and video search, smart and creative collections, slideshows and video review; and
- archive control, detector evaluation and detector rollout.

It also runs five background services: archive advancement (sync, analysis and, when enabled, video processing after photos), identity match regeneration with provisional clustering, captions, semantic embeddings and place enrichment. The video processing code lives in `PhotoIdentity.VideoProcessing`.

The API reads local canonical and derived state from PostgreSQL-backed application services. Heavy batch inference must not run inside interactive HTTP requests.

## `PhotoIdentity.Web`

A responsive hosted Blazor WebAssembly application for Windows and supported phone browsers.

It supports:

- continuous and paged face review;
- individual and preview-first grouped decisions;
- exact-model ranked suggestions;
- person creation, correction, rename, merge and audit;
- review-state and model-revision progress filters;
- person-based collection browsing with any/all semantics and fixed thumbnails; and
- photo and video search, slideshows, video review, archive control and settings.

The application is unauthenticated and is intended only for localhost or a trusted private network.

## Verification and governance tools

- **`PhotoIdentity.Models`** supports pinned model installation and verification workflows.
- **`PhotoIdentity.ReviewVerification`** exercises the published local review application with disposable PostgreSQL fixtures and privacy-boundary assertions.
- **`tools/model-lab`** remains an optional isolated Python workspace for conversion or analysis when Python is materially better. It exchanges documented neutral files and does not own canonical data.

## Shared operational rule

Executables may share application contracts and infrastructure adapters, but only the trusted Windows control plane owns the canonical PostgreSQL catalogue and human review history. Portable workers receive explicit neutral inputs and return derived outputs for validated downstream use.

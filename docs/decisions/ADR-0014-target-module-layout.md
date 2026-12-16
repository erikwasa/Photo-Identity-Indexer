---
id: ADR-0014
title: Split Core into feature modules, one at a time
status: accepted
date: 2026-12-16
supersedes: []
superseded_by: []
---

# ADR-0014: Split Core into feature modules, one at a time

## Context

[ADR-0001](ADR-0001-modular-monolith.md) chose a modular monolith, but the projects are split by technology, not by
feature. `Core` holds the records, rules and interfaces of every feature, so nothing stops one feature from using
another's internals. `Api` also references `Cli`, because production video processing lives there.

This ADR refines ADR-0001. It moves no code.

### Current project graph

Generated from the `ProjectReference` items in `src/**/*.csproj` at `f1397430`. Names omit `PhotoIdentity.`.

```mermaid
flowchart TD
  Api --> Cli & Core & Imaging.OpenCv & Persistence.Postgres & Recognition.Onnx & Source.Local & Source.OneDriveSync & Web & Worker
  Cli --> Core & Imaging.OpenCv & Persistence.Postgres & Recognition.Onnx & Source.Local & Source.OneDriveSync & Transfer.Bundles & Worker
  Worker --> Core & Imaging.OpenCv & Recognition.Onnx & Source.Local & Source.OneDriveSync & Transfer.Bundles
  Imaging.OpenCv --> Core
  Persistence.Postgres --> Core
  Recognition.Onnx --> Core
  Source.Local --> Core
  Source.OneDriveSync --> Core
  Transfer.Bundles --> Core
```

To regenerate the edges, run this in PowerShell from the repository root:

```powershell
Get-ChildItem src -Recurse -Filter *.csproj | Sort-Object BaseName | ForEach-Object {
  [xml] $project = Get-Content $_.FullName -Raw
  $refs = $project.SelectNodes('//ProjectReference') |
    ForEach-Object { ($_.Include -split '[\\/]')[-1] -replace '^PhotoIdentity\.|\.csproj$' } | Sort-Object
  if ($refs) { "$($_.BaseName -replace '^PhotoIdentity\.') --> $($refs -join ' & ')" }
}
```

`tools/` and `tests/` reference `src/`, never the other way round.

## Decision

### Target layout

| Layer | Projects | May reference |
|---|---|---|
| Hosts | `Api`, `Cli` | Everything below, and `Api` → `Web`. Never each other |
| Shared host libraries | `Worker`, new `VideoProcessing` | Infrastructure, modules, `Core`. Never each other |
| Infrastructure | `Persistence.Postgres`, `Recognition.Onnx`, `Imaging.OpenCv`, `Source.*`, `Transfer.Bundles` | Modules, `Core`. Never each other |
| Modules | new `Catalog`, `Faces`, `Video`, `Collections`, `Captioning` | `Core`, and only the modules shown below |
| Shared kernel | `Core` | Nothing |

`Web` stays separate and references no other project.

```mermaid
flowchart TD
  Hosts["Hosts: Api, Cli"] --> Libs["Shared host libraries: Worker, VideoProcessing"]
  Libs --> Infra["Infrastructure"]
  Infra -- "implements interfaces of" --> Modules
  subgraph Modules
    Collections --> Catalog
    Collections --> Faces
    Video --> Catalog
    Captioning
  end
  Modules --> Core["Core (shared kernel)"]
```

A layer may also skip levels downwards. The arrows between modules are the only ones allowed; a new one needs a new ADR.

| Module | Contents, by current `Core` folder |
|---|---|
| `Captioning` | `IPhotoCaptionRepository.cs`, generated-text evidence and guard; caption prompt and output normalizer from `Api` |
| `Collections` | The rest of `Collections`: smart, creative and manual collections, photo search ranking, slideshow exposure |
| `Video` | Every `*Video*` file in `Catalogue` and `Processing` |
| `Faces` | `Recognition`, `Review`, `Clustering`, `People`, and the face-derivative files in `Imaging` |
| `Catalog` | `Sources`, `Places`, `Tags`, and the rest of `Catalogue`, `Processing` and `Imaging` |
| `Core` (stays) | `Identifiers`, `Geometry`, `ImageFrame`, `Sha256Digest`, `PhotoSearchModes` |

### Choices behind the layout

- **`Core` becomes the shared kernel.** It keeps its name and shrinks. A new `SharedKernel` project would change about
  500 files for a name.
- **Infrastructure projects keep their names.** `Persistence.Postgres` is the "Infrastructure.Postgres" of the plan, and
  `Recognition.Onnx` with `Imaging.OpenCv` is "Infrastructure.Inference".
- **One PostgreSQL project.** There is one schema and one migration chain, so persistence isn't split by module.
- **Modules hold records, rules and interfaces.** They contain no SQL, OpenCV, ONNX or HTTP endpoint code.
  Endpoints and background services stay in `Api`.
- **`VideoProcessing` is a host library, not a module.** The video code that `Api` takes from `Cli` uses PostgreSQL and
  OneDrive classes directly. As a host library it can move unchanged. Inside `Video` it would create a reference cycle
  with `Persistence.Postgres` until up to 19 PostgreSQL classes had interfaces.
- **Namespaces follow the project**, for example `PhotoIdentity.Faces.Review`. Consumers only change `using` lines.

### Extraction steps

One issue and one move-only PR per step, with no logic change. A module can leave `Core` only when nothing left in
`Core` uses it, and this order meets that rule. It is also least entangled first.

| Step | Extract | Files / lines in `Core` | `src/` files that use it | Split first |
|---|---|---|---|---|
| 1 | `Captioning` ([#877](https://github.com/erikwasa/Photo-Identity-Indexer/issues/877)) | 2 / 318 | 6 | `CreativeCollectionDeterministicCaption` stays behind for `Collections` |
| 2 | `Collections` | 18 / 3,494 | 29 | `PhotoSearchModes` stays in `Core`; `Video` uses it too |
| 3 | `Video` | 19 / 2,801 | 50 | — |
| 4 | `Faces` | 43 / 3,814 | 98 | `Sha256Digest` moves out of `ModelDescriptor.cs` and stays in `Core` |
| 5 | `Catalog` | 45 / 3,715 | 115 | — |

Independent of this order, [#921](https://github.com/erikwasa/Photo-Identity-Indexer/issues/921) moves the video code that
`Api` uses from `Cli` to the new `VideoProcessing` project, and removes the `Api` → `Cli` reference. That code and what it
uses in `Cli` span 26 files (6,249 lines). This is an upper bound, because some of those files also hold commands.

The counts are from `f1397430` and match type names in the source text, so they are approximate. The boundaries and the
order were checked by compiling a scratch copy of `Core` split this way: every module built with only the allowed
references, and what was left of `Core` built after each step. Infrastructure, hosts and tests were not part of that check.

### Enforcement

`tests/PhotoIdentity.Architecture.Tests` ([#877](https://github.com/erikwasa/Photo-Identity-Indexer/issues/877)) checks the
rules against the `.csproj` references. Each step adds its module. Existing tests stay in their current test projects.

## Consequences

### Positive

- The compiler stops accidental dependencies between features.
- The work can stop after any step and leave a consistent solution.
- `Api` no longer depends on operator and pilot commands once #921 is done.

### Negative

- The solution grows from 11 to 17 projects under `src/`.
- Steps 4 and 5 each change `using` lines in about 100 `src/` files and about as many test and tool files.
- Feature logic in `Api`, such as caption and place enrichment services, stays there. Moving it needs separate issues.
- `Persistence.Postgres` still references every module, so SQL that crosses features is not prevented.

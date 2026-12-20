# Architecture overview

Photo Identity Indexer finds people in a private photo and video archive. It is a .NET modular monolith on the
maintainer's Windows computer. PostgreSQL (Podman on WSL2) is the only catalogue. Originals are read-only.

## How a photo moves through the system

1. **Sync:** the archive scan records each content version of a source copy as an immutable revision.
2. **Analyse:** an API background service detects faces and stores crops, embeddings and proxies. Enabled videos follow,
   one at a time, after photos.
3. **Match:** embeddings from one exact model revision rank suggestions and cluster unknown faces.
4. **Review:** the maintainer assigns, rejects or corrects people in the browser. Review history is append-only.
5. **Browse:** collections, search and slideshows prefer derived images over originals.

Captions, semantic search embeddings and place names come from other API background services.

## Modules

An arrow means "references"; an arrow to or from the group applies to all four projects in it. Names omit `PhotoIdentity.`.

```mermaid
flowchart TD
  Api["Api"] --> Web["Web"]
  Api --> Worker["Worker"]
  Cli["Cli"] --> Worker
  Api --> Video["VideoProcessing"]
  Cli --> Video
  Api --> PG["Persistence.Postgres"]
  Cli --> PG
  Video --> PG
  Cli --> Bundles["Transfer.Bundles"]
  Worker --> Bundles
  Api --> Media
  Cli --> Media
  Worker --> Media
  subgraph Media["Source and media adapters"]
    Local["Source.Local"]
    OneDrive["Source.OneDriveSync"]
    Imaging["Imaging.OpenCv"]
    Onnx["Recognition.Onnx"]
  end
  Video --> OneDrive
  Video --> Imaging
  PG --> Captioning["Captioning"]
  Api --> Captioning
  Cli --> Captioning
  PG --> Collections["Collections"]
  Api --> Collections
  Cli --> Collections
  Imaging --> Collections
  PG --> Faces["Faces"]
  Api --> Faces
  Cli --> Faces
  Worker --> Faces
  Video --> Faces
  Bundles --> Faces
  Imaging --> Faces
  Onnx --> Faces
  Collections --> Faces
  PG --> VideoModule["Video"]
  Api --> VideoModule
  Cli --> VideoModule
  Video --> VideoModule
  OneDrive --> VideoModule
  PG --> Catalog["Catalog"]
  Api --> Catalog
  Cli --> Catalog
  Worker --> Catalog
  Video --> Catalog
  Local --> Catalog
  OneDrive --> Catalog
  Imaging --> Catalog
  Collections --> Catalog
  VideoModule --> Catalog
  Captioning --> Core["Core"]
  Catalog --> Core
  Collections --> Core
  Faces --> Core
  VideoModule --> Core
  PG --> Core
  Bundles --> Core
  Media --> Core
  Api --> Core
  Cli --> Core
  Worker --> Core
  Video --> Core
```

| Project | Responsibility |
|---|---|
| `Core` | Shared kernel: identifiers, geometry, image frames, SHA-256 digests and search modes |
| `Captioning` | Feature module: caption records, prompt, output rules and repository interface |
| `Catalog` | Feature module: sources, revisions, places, tags, processing runs, review proxies and photo quality records |
| `Collections` | Feature module: smart, creative and manual collections, photo search ranking, slideshow exposure |
| `Faces` | Feature module: face recognition contracts and model descriptors, review, clustering, people and face-derivative records |
| `Video` | Feature module: video catalogue records, frame sampling and evidence, search ranking, admission, retention and scratch rules, guarded tool execution |
| `Persistence.Postgres` | Catalogue schema, queries and writes |
| `Source.*` | File discovery, metadata, OneDrive availability and staging |
| `Imaging.OpenCv` | Decoding, face alignment, crops, thumbnails and proxies |
| `Recognition.Onnx` | Face and semantic models with their preprocessing |
| `Transfer.Bundles` | Checksummed job/result bundles without people or review history |
| `Worker` | Sync, analysis and bundle library; its own executable is a placeholder |
| `VideoProcessing` | Video metadata, proxies, posters and job attempts, shared by `Api` and `Cli` |
| `Cli` | Operator and evaluation commands |
| `Api` | Production host: HTTP endpoints, background services, Web client files |
| `Web` | Blazor client and the HTTP contracts shared with `Api` |

## Rules

Project references enforce the first two; the rest are conventions.

- `Core` and `Web` reference no other project. Adapters reference only `Core` and feature modules.
- Feature modules are being split out of `Core` one at a time ([ADR-0014](../decisions/ADR-0014-target-module-layout.md)).
  A module references only the projects that the ADR allows; `tests/PhotoIdentity.Architecture.Tests` checks this.
- OpenCV and ONNX types stay inside their adapters. Browser contracts use opaque IDs, never source paths.
- `Worker` reaches the catalogue only through `Catalog` interfaces; its bundle path uses no catalogue or people data.
- Long batch work belongs in background services, not HTTP requests. C# is the default.

## Data

- **Canonical:** sources, revisions, people, assignments, rejections, review history and run state.
- **Derived (replaceable but sensitive):** detections, crops, embeddings, suggestions and proxies.
- Changed content creates a new revision, so old results are never reused for it.
- A model revision is its ID, SHA-256 and preprocessing. Scores from different revisions are not comparable.
- An assignment links a person to a face, not to a model. Automatic assignment is opt-in, traceable and correctable.

## Trust boundary

Catalogue, people and biometric data stay local by default. The web app has no login: localhost or a trusted private
network only. Data can leave through:

- **Captions:** photo thumbnails and video caption stills go over HTTPS to our own Azure caption Container App, the only
  place captioning runs; nothing is kept there ([ADR-0015](../decisions/ADR-0015-azure-only-caption-service.md)).
- **Place names:** photo coordinates go to GeoNames if a username is configured.
- **Backups:** an optional, operator-requested copy to a OneDrive-synchronised folder.
- **Other remote inference:** separately authorized work only
  ([ADR-0013](../decisions/ADR-0013-optional-operator-controlled-remote-compute.md)).

More: [applications](applications.md), [data model](data-model.md), [matching](identity-matching.md),
[bundles](portable-bundles.md), [privacy](security-and-privacy.md), [decisions](../decisions/README.md), [glossary](../glossary.md).

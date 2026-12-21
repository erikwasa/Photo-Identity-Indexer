# Photo Identity Indexer

Photo Identity Indexer is a private, local-first system for detecting, reviewing and finding people in a personal photo archive.

The maintainer-controlled Windows computer is the trusted application/control environment. It runs the normal workflow, accesses Personal OneDrive through the Windows sync client, and owns canonical identities, review history and private data. PostgreSQL on the maintainer's hardware is the sole writable production catalogue. Deliberately selected inference inputs may temporarily leave the machine for approved operator-controlled Azure processing.

Local processing is the standard workflow. [ADR-0013](docs/decisions/ADR-0013-optional-operator-controlled-remote-compute.md) permits manually attached, bounded inference on applications/models operated within our Azure resources—not unvetted third-party black-box services. **Captioning runs only on our Azure caption Container App** ([ADR-0015](docs/decisions/ADR-0015-azure-only-caption-service.md)): photo thumbnails, video caption stills and, for each video, the text of those captions (to combine them into one description) are sent to it over HTTPS (nothing is kept there), and there is no local captioning. The retired Azure VM/checkpointing roadmap remains historical.

## Start here

Follow the [local operator guide](docs/operations/local-operator-guide.md) for the normal packaged/local operating workflow.

Use these references when you need more detail:

- [Documentation index](docs/index.md)
- [Architecture overview](docs/architecture/overview.md)
- [PostgreSQL operations](docs/operations/postgresql-operations.md)
- [Security and privacy](docs/architecture/security-and-privacy.md)

## Runtime

The production catalogue is PostgreSQL running in Podman on WSL2 on the maintainer's Windows computer; see [PostgreSQL local runtime](docs/operations/postgresql-local-runtime.md). SQLite is retired and is not a supported catalogue.

## Development status

Work items, their status and completion evidence live in GitHub Issues and their pull requests. The old repository work-item registry under `docs/archive/delivery/` is historical and not maintained.

## Prerequisites

- Windows
- .NET 10 SDK for development/source verification
- PowerShell 7 or Windows PowerShell
- Podman/WSL2 PostgreSQL runtime for the accepted production catalogue
- Local disk space for PostgreSQL, derivatives, analysis output, packages and backups
- A trusted private network for supported phone/browser access
- Personal photos and generated biometric data kept outside the repository

## Verify the repository

From the repository root:

```powershell
./build.ps1
./test.ps1
./scripts/ops/verify-local.ps1 -InstallModels
./scripts/ops/verify-review.ps1 -Mode Smoke -Configuration Release
./scripts/db/verify-postgres.ps1
```

`verify-review.ps1` needs a throwaway PostgreSQL server; see the
[local operator guide](docs/operations/local-operator-guide.md#1-build-and-verify-the-application).

[scripts/README.md](scripts/README.md) lists every operator script and whether it is safe to run.

## Supported production workflow

The accepted production workflow is:

1. configure the Personal OneDrive-synchronised archive outside the repository;
2. synchronize included archive coverage through the local application;
3. process immutable revisions with the governed detector and SFace embedder using bounded original hydration;
4. review faces and maintain people through the local browser application;
5. regenerate or apply governed identity suggestions;
6. browse Smart Collections, photo details and slideshow surfaces from the same production catalogue;
7. continue with small incremental archive updates rather than rebuilding the catalogue; and
8. back up and verify the PostgreSQL catalogue using the documented stopped-application procedure.

The [local operator guide](docs/operations/local-operator-guide.md) is the authoritative normal operating path. Other documents explain individual subsystems or retained historical experiments.

## Privacy boundary

Do not commit personal photos, names, face crops, embeddings, catalogues, model binaries, credentials, tokens, real evaluation manifests, reports or private paths.

The browser application is unauthenticated. Bind it only to localhost or a trusted private network, restrict any firewall rule to the intended private profile, and never expose it to the public internet.

Original photos are read-only inputs and must not be modified.
# Scripts

Operator and verification scripts. The repository root keeps only the entry points: `build.ps1`, `test.ps1`,
`Start-PhotoIdentity.ps1` and `Start-PhotoIdentity.cmd`. Run these scripts from the repository root, for
example `./scripts/db/verify-postgres.ps1`. Paths they resolve, such as `deploy/postgres`, `artifacts/` and an
adjacent `PhotoIdentity.launcher.json`, are relative to the repository root, not to the script's folder.

The Safety column says what a script can change when you run it with its default parameters:

- **read-only**: reads files, the API or the catalogue. It writes only its own report or output files.
- **writes DB**: changes the catalogue, a restore copy or a test database, or deletes backup files.
  Ask for `/db-backup` first where the operations guide says so.
- **touches originals**: reads or changes source photo and video folders. No script here writes originals.

Switches named in brackets are what turns a dry run into a write.

| Script | What it does | Safety |
| --- | --- | --- |
| `db/backup-postgres-catalogue.ps1` | `pg_dump` of one catalogue database to a dump plus a SHA-256 manifest. | read-only (reads the catalogue, writes the dump) |
| `db/backup-postgres-catalogue-improved.ps1` | Streams `pg_dump` to a Windows file, checks free space, verifies the archive with `pg_restore` and can copy it to OneDrive. | read-only (reads the catalogue, writes the dump) |
| `db/manage-postgres-backups.ps1` | Inventories backups. It can also register pre-change backups, set the recovery checkpoint, and remove superseded or pre-change dumps. | read-only; deletes backup files with [`-RemovePreChange`/`-RemoveSuperseded` + `-ConfirmRemoval`] |
| `db/manage-postgres-restores.ps1` | Lists restore-verification databases and removes one that the restore verifier owns. | read-only; writes DB with [`-RemoveDatabase` + `-ConfirmRemoval`] |
| `db/postgres-restore-lifecycle.ps1` | Shared helpers for restore-copy ownership and cleanup. Dot-sourced by the two scripts above it; not run directly. | n/a (library) |
| `db/verify-postgres-backup-restore.ps1` | Restores a dump into a separate, marked verification database and checks it. | writes DB (creates and drops its own restore copy only) |
| `db/verify-postgres.ps1` | Starts the `deploy/postgres` Compose service, checks Windows/WSL connectivity, and runs the live PostgreSQL test suite. | writes DB (disposable test databases; starts the container) |
| `measure/measure-postgres-gallery-plan.ps1` | Runs `tools/postgres-gallery-plan.sql` (query plans) against the catalogue and writes an aggregate report. | read-only |
| `measure/measure-slideshow-performance.ps1` | Times the slideshow preparation API against a running app. Resets the throughput diagnostics and creates, then deletes, a preparation session. | writes app diagnostics/session state only |
| `measure/measure-slideshow-browser-performance.ps1` | Reads the slideshow throughput diagnostics after a browser run. | read-only; resets diagnostics with [`-Reset`] |
| `ops/azure-caption-state.ps1` | Variables for the temporary Azure caption Container App (ADR-0011/0013). Dot-source it; it runs nothing. | read-only |
| `ops/exclude-exact-duplicates-by-prefix.ps1` | Plans exact-duplicate exclusions that keep one prefix (default `fideli/`) and writes the plan to `artifacts/`. | read-only; writes DB through the API with [`-Apply`] |
| `ops/resolve-exact-duplicates.ps1` | Plans exact-duplicate resolutions and writes the plan to `artifacts/`. | read-only; writes DB through the API with [`-Apply`] |
| `ops/review-metadata-enrichment.ps1` | Groups a metadata-enrichment report by rules and writes an approved-photo list. | read-only (local JSON files only) |
| `ops/Get-PhotoIdentityApprovedInference.ps1` | Reads the approved inference settings from the launcher configuration. It can check the local Ollama with `-VerifyOllama`. | read-only |
| `ops/verify-local.ps1` | Local Windows verification checkpoint: build, tests, and optional model install and CLI smoke. | read-only (writes `.artifacts/` only) |
| `ops/verify-review.ps1` | Prepares and smoke-tests the published review app with synthetic data. | read-only (synthetic data under `.artifacts/`) |
| `video/Get-PhotoIdentityApprovedVideoTools.ps1` | Resolves the approved FFmpeg/FFprobe paths and checks their SHA-256 hashes. | read-only |
| `video/Test-PhotoIdentityVideoSearchIsolation.ps1` | Video search regression against a running app (WI-0191). | read-only |
| `install/Package-PhotoIdentity.ps1` | Builds the self-contained Windows package under `.artifacts/packages`. | read-only (build output only) |
| `install/verify-package.ps1` | Builds the package and smoke-tests it in a temporary folder. | read-only (temporary data only) |
| `install/verify-launcher.ps1` | Publishes the API and smoke-tests `Start-PhotoIdentity.ps1` with a temporary configuration. | read-only (temporary data only) |
| `evaluate-photo-search.ps1` | Runs photo-search queries against a running app and reports the results. | read-only |
| `Test-DocLinks.ps1` | Checks that relative Markdown links resolve (`README.md` and `docs/index.md` by default). | read-only |

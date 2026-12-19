# PowerShell smoke checks

`review-metadata-enrichment.smoke.ps1` exercises WI-0163's grouped review helper against temporary synthetic report/rule files. Run it from any working directory with PowerShell:

```powershell
pwsh -NoProfile -File .\tests\PowerShell\review-metadata-enrichment.smoke.ps1
```

`package-postgres-startup-retry.smoke.ps1` is Windows-specific. It copies the packaged `PhotoIdentity.cmd` entry point into a temporary fixture, simulates one PostgreSQL `57P03` startup failure followed by success, and verifies that an unrelated PostgreSQL failure is not retried:

```powershell
pwsh -NoProfile -File .\tests\PowerShell\package-postgres-startup-retry.smoke.ps1
```

WI-0208 restores use two additional **source-free tests**. They never start Podman or access a real database: the first exercises ownership/cleanup guards and atomic report writes, and the second invokes the real restore verifier against an in-process fake Podman boundary (success, retention, resume, duplicate retry, interruption, failure and protected cleanup):

~~~powershell
pwsh -NoProfile -File .\tests\PowerShell\postgres-restore-lifecycle.tests.ps1
pwsh -NoProfile -File .\tests\PowerShell\postgres-restore-verifier.integration.ps1
~~~

A separate **opt-in real Podman/PostgreSQL fixture** uses a new randomly named Compose project and synthetic schema, and requires `-ConfirmDisposableService`:

~~~powershell
pwsh -NoProfile -File .\tests\PowerShell\postgres-restore-disposable.integration.ps1 -ConfirmDisposableService
~~~

Real Windows/Podman acceptance is documented separately in [the WI-0208 operator procedure](../../docs/operations/postgresql-operations.md#full-restore-acceptance-run).

The Windows streaming PostgreSQL backup helper has source-free tests for
native stdout/stdin byte handling, failure exit propagation, collision-safe
publication, space preflight and path guards. They use `cmd.exe` instead of
Podman, never touch production, and run in Windows CI:

~~~powershell
pwsh -NoProfile -File .\tests\PowerShell\postgres-streaming-backup.tests.ps1
~~~

`launcher-stop-resume.tests.ps1` checks `Start-PhotoIdentity.ps1 -Stop` against a scripted loopback fake server:
with advancement running, stop pauses before shutdown and the next start resumes it; with advancement idle, stop
only shuts down. It starts no real server, database or media access, and runs from `scripts/install/verify-launcher.ps1` in Windows CI:

~~~powershell
powershell.exe -NoProfile -File .\tests\PowerShell\launcher-stop-resume.tests.ps1
~~~

`claude-hooks.tests.ps1` feeds synthetic payloads to the Claude Code hooks in `.claude/hooks/`
(push rules, guarded paths, malformed input, the Stop hook) and checks `.claude/settings.json`: the media
Read denies, the push/merge/reset denies, the `gh api`/`dotnet ef`/container `ask` rules, and that no
`allow` rule covers a blocked action. It uses temporary Git repositories, never pushes, and runs in Windows CI:

~~~powershell
pwsh -NoProfile -File .\tests\PowerShell\claude-hooks.tests.ps1
~~~

`review-smoke-privacy.tests.ps1` checks that the published review smoke test fails when a response
contains the database name, the artifact directory or a private field. It uses synthetic strings
only, starts no server or database, and runs in Windows CI:

~~~powershell
pwsh -NoProfile -File .\tests\PowerShell\review-smoke-privacy.tests.ps1
~~~

A real PostgreSQL backup, independently downloaded OneDrive copy and isolated
restore still require the manual operator checks documented in
[PostgreSQL production operations](../../docs/operations/postgresql-operations.md).

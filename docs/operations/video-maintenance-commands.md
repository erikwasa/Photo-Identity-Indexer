# Video maintenance commands

Nine operator commands repair or clean up video data. Nothing runs them automatically: use them by hand when
you need them. Each one is a subcommand of `PhotoIdentity.Cli`; `--help` lists every option and limit.

| Command | Use it to | Reads originals | `--apply` changes |
|---|---|---|---|
| [`video metadata refresh`](#video-metadata-refresh) | Fill in missing technical fields for one video | Yes, also in a dry run | Catalogue |
| [`video derivatives maintain`](#video-derivatives-maintain) | Remove invalid proxies, or the oldest ones above a quota | No | Catalogue and proxy files |
| [`video derivatives retention-plan`](#video-derivatives-retention-plan) | Preview what a proxy quota would evict | No | Nothing; it has no `--apply` |
| [`video derivatives requeue`](#video-derivatives-requeue) | Let one removed proxy be made again | No | Catalogue |
| [`video derivatives recover`](#video-derivatives-recover) | Delete proxy files that the catalogue doesn't know | No | Proxy files |
| [`video scratch-cleanup`](#video-scratch-cleanup) | Delete old temporary video folders | No | Temporary folders |
| [`video posters`](#video-posters) | Make poster images from local originals | Yes, also in a dry run | Catalogue and poster files |
| [`video posters-from-proxies`](#video-posters-from-proxies) | Make poster images from existing proxies | No | Catalogue and poster files |
| [`video posters-cleanup`](#video-posters-cleanup) | Delete posters of replaced or excluded videos | No | Catalogue and poster files |

All of them:

- are dry runs unless you add `--apply`. Run the dry run first and read the counts;
- never change or delete originals, and never hydrate OneDrive files. Online-only videos are skipped or refused;
- need PostgreSQL on localhost, except `scratch-cleanup`, which uses no database.

Before an `--apply` that changes the catalogue, take a backup as described in
[PostgreSQL operations](postgresql-operations.md).

## Set up the session

Run from the repository root. Replace the three paths with your own.

```powershell
$launcherPath = @(
    $env:PHOTOIDENTITY_LAUNCHER_CONFIG
    (Join-Path (Get-Location) 'PhotoIdentity.launcher.json')
    (Join-Path $env:LOCALAPPDATA 'PhotoIdentity\launcher.json')
) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
$launcher = Get-Content -LiteralPath $launcherPath -Raw | ConvertFrom-Json
$variableName = $launcher.postgresConnectionEnvironmentVariable
$db = @('--postgres-connection-env', $variableName, '--database', 'DATABASE_NAME')
$tools = .\scripts\video\Get-PhotoIdentityApprovedVideoTools.ps1

$source = 'ABSOLUTE_VIDEO_SOURCE_FOLDER'      # the registered source folder with the originals
$cache = Join-Path $env:LOCALAPPDATA 'PhotoIdentity\video-worker-cache'    # proxies
$posters = Join-Path $env:LOCALAPPDATA 'PhotoIdentity\video-derivatives'   # posters

function Invoke-PhotoCli { dotnet run --project src/PhotoIdentity.Cli -c Release -- @args }
```

The connection string must be in the environment variable that the launcher names. `$cache` and `$posters` are the
application's defaults. Use your own values if you set `PhotoIdentity:VideoProcessing:CacheRoot` or
`PhotoIdentity:VideoPosterRoot`.

### Stop video processing first

The four `video derivatives` commands need video processing to be off, with no running jobs. Turn off
**Process videos** in Settings and wait for the current video to finish. Queued jobs are kept. Turn it on again when
you are done.

Don't use `video jobs stop` for this: it also cancels every queued job.

## Metadata

### `video metadata refresh`

Reads one local original with FFprobe and fills in technical fields that are empty in the catalogue, such as camera,
bitrate and audio. It never overwrites an existing value. It refuses if the file's SHA-256 no longer matches the catalogue.
`--revision` is the revision ID shown in Video Details.

```powershell
Invoke-PhotoCli video metadata refresh --enable-video --revision REVISION_ID --source-root $source `
    --ffprobe $tools.FfprobePath --ffprobe-sha256 $tools.FfprobeSha256 @db
```

To write, add `--apply --acknowledge-metadata-only`. For Samsung camera fields, also add
`--enable-samsung-vendor-camera --exiftool PATH --exiftool-sha256 HASH`.

## Proxies

### `video derivatives maintain`

Removes proxies whose video was replaced, excluded or deleted, and proxies whose file is missing or has the wrong size.
With `--quota-mib` it also removes the oldest valid proxies until the total is under the quota. The catalogue
record goes first, then the file.

```powershell
Invoke-PhotoCli video derivatives maintain --cache-root $cache @db
```

`--verify-hashes` also checks file contents, which is slower. One run handles at most 32 records (default 16). If the
report says `moreCandidates: true`, run it again. A removed proxy is not made again until you use `requeue`.

### `video derivatives retention-plan`

Shows how many proxies would have to go to fit a quota plus one new proxy. It is always read-only.

```powershell
Invoke-PhotoCli video derivatives retention-plan --cache-root $cache --quota-mib 1024 @db
```

Exit code 1 means that the plan can't fit the quota or can't verify the cache; `reason` says why.

### `video derivatives requeue`

Puts one proxy job that `maintain` removed back in the queue. The video must still be current and not excluded.
The proxy is made when video processing is on again.

```powershell
Invoke-PhotoCli video derivatives requeue --job-id JOB_ID @db
```

The dry run doesn't check the job. With `--apply`, `changed: false` and exit code 1 mean that the job can't be requeued.

### `video derivatives recover`

Deletes proxy files left behind by a crash: files that no catalogue record points to and that are at least 72 hours old.
It keeps every registered proxy and refuses files it doesn't recognise.

```powershell
Invoke-PhotoCli video derivatives recover --cache-root $cache @db
```

One run handles at most 64 unregistered files (`--max-files`, default 32). Registered proxies don't count, so the cache can
hold any number of them. Every other file counts, also recent ones and files it refuses. If there are more than the limit,
or more than 256 unregistered files and folders in total, the command stops without deleting anything.

## Temporary files

### `video scratch-cleanup`

Deletes temporary folders that the application made for video work and that are at least 48 hours old. It only deletes
folders with the application's own marker file.

```powershell
Invoke-PhotoCli video scratch-cleanup --scratch-root $cache
```

The application keeps these folders directly under the proxy cache. The `refused` count includes every other folder there,
such as the proxies themselves; those are never deleted.

## Posters

### `video posters`

Makes poster images from local originals that are already in the catalogue and have standard Rec.709 colour. HDR and unknown
colour are skipped. The source folder must be registered by `video ingest`.

```powershell
Invoke-PhotoCli video posters --enable-video --source $source --derivatives $posters `
    --ffmpeg $tools.FfmpegPath @db
```

One run handles 8 videos by default, at most 25 (`--max-videos`).

### `video posters-from-proxies`

Makes poster images for videos that have a proxy but no poster. Prefer this one when a proxy exists, because it doesn't
open the original. Turn off **Process videos** before `--apply`.

```powershell
Invoke-PhotoCli video posters-from-proxies --enable-video --cache-root $cache --derivatives $posters `
    --ffmpeg $tools.FfmpegPath --ffmpeg-sha256 $tools.FfmpegSha256 `
    --ffprobe $tools.FfprobePath --ffprobe-sha256 $tools.FfprobeSha256 @db
```

One run handles 1 video by default, at most 3 (`--max-videos`).

### `video posters-cleanup`

Deletes posters made by `video posters` whose video was replaced or excluded, once they are at least 24 hours old.
It doesn't touch posters made from proxies, or files it can't match to a known video.

```powershell
Invoke-PhotoCli video posters-cleanup --enable-video --source $source --derivatives $posters @db
```

One run deletes at most 25 posters.

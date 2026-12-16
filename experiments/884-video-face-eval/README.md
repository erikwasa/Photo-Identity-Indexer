# Video face evaluation (spike #884)

Measures how many listed people in a private set of videos can be found and named. This is spike code: nothing in `src/` may use it.

## Run

From the repository root, in PowerShell 7:

```powershell
$eval = 'experiments/884-video-face-eval/eval.cs'
dotnet run $eval -- self-test    # made-up data only

$t = ./scripts/video/Get-PhotoIdentityApprovedVideoTools.ps1
$models = '<folder with the YuNet and SFace .onnx files>'
dotnet run $eval -- tune $t.FfmpegPath $t.FfprobePath $models
dotnet run $eval -- holdout $t.FfmpegPath $t.FfprobePath $models    # once, at the end
```

`smoke <ffmpeg> <ffprobe> <models> <clip>` checks frame extraction and timing on one generated clip. It doesn't use the catalogue.

## What it reads and writes

- **Reads** the video copies and `labels.csv` in `PHOTOID_EVAL_ROOT`. From the local catalogue, over a read-only connection, it reads person names, person IDs and confirmed photo-face embeddings.
- **Writes** `split.json` in `PHOTOID_EVAL_ROOT`, and `lookup-errors.txt` there if a listed name is missing or ambiguous.
- **Prints** totals only. Frames, crops and embeddings stay in memory.

## Definitions (fixed before the baseline run)

| Term | Definition |
|---|---|
| Frames | One per second, evenly spaced, at least 8 per video, no maximum |
| Detector | YuNet. Session 1 (baseline): the whole frame in one pass. Session 2: the whole frame plus 1024 px tiles with 0.20 overlap, merged at 0.30 |
| Usable face | Detector confidence ≥ 0.80 and shortest side ≥ 32 px |
| Faces to review | Usable faces, best first (confidence × size), skipping any with similarity ≥ 0.50 to one already kept |
| Has a usable face | A usable face has similarity ≥ 0.363 to the listed person's confirmed photos |
| Usable-face upper bound | The smaller of listed people and faces to review, per video |
| Top-3 recall | The listed person is in the top 3 of at least one face to review |
| Automatic | Rank 1 with score ≥ 0.70 and margin ≥ 0.10 on a face to review |
| Semi-automatic / manual | In a top 3 but not automatic / not in any top 3 |
| Unlisted automatic name | An automatic name that isn't listed for the video: wrong, or left out of the labels |
| Top 3 in videos where not listed | How often listed people are suggested for the other videos in the same split. Shows how much of the recall could be luck |
| Suggested maximum frames | The smallest of 8, 16, 32, 64, 128 that finds at most one person fewer than no maximum, for both usable faces and top 3 |

People are counted once per video they are listed for. Videos are split by a hash of `video_id`: 6 `holdout`, the rest `tune`.

`holdout` was run on 2026-12-17 and decided the result, so don't use it to tune anything else.

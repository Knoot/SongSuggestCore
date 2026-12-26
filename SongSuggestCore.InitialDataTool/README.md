# SongSuggestCore InitialData Tool

Updates SmartSongSuggest bundled `InitialData` through SongSuggestCore C# refresh code.

Run from the shared workspace root:

```powershell
dotnet run --project .\SongSuggestCore\SongSuggestCore.InitialDataTool -- `
  --initial-data-dir .\SmartSongSuggest\TaohSongSuggest\Configuration\InitialData `
  --all-song-data
```

Song data updates bump the minor `songLibraryVersion` by default. Add `--large-song-library-update` when the update should bump the major version.
Use `--bump-song-library-version` only when you need to bump `songLibraryVersion` without refreshing data.

Useful targeted runs:

```powershell
dotnet run --project .\SongSuggestCore\SongSuggestCore.InitialDataTool -- `
  --initial-data-dir .\SmartSongSuggest\TaohSongSuggest\Configuration\InitialData `
  --scoresaber-songs

dotnet run --project .\SongSuggestCore\SongSuggestCore.InitialDataTool -- `
  --initial-data-dir .\SmartSongSuggest\TaohSongSuggest\Configuration\InitialData `
  --beatleader --accsaber

dotnet run --project .\SongSuggestCore\SongSuggestCore.InitialDataTool -- `
  --initial-data-dir .\SmartSongSuggest\TaohSongSuggest\Configuration\InitialData `
  --beatsaver-metadata --beatsaver-max 100
```

ScoreSaber PPv3 uses the player's v2 suggestions and PBs. No ScoreSaber population
is collected or packaged. The legacy song commands above update the original
library for older clients. They do not regenerate the separate PPv3 snapshot in
RankedCatalog. Keep its JSON and SHA-256 manifest together.

## Ranked catalog

From the workspace root, export to a new directory outside the game:

```powershell
dotnet run --project SongSuggestCore/SongSuggestCore.InitialDataTool -c Release -- catalog full SmartSongSuggest/TaohSongSuggest/Configuration/InitialData/RankedCatalog .local/catalog/full
dotnet run --project SongSuggestCore/SongSuggestCore.InitialDataTool -c Release -- catalog incremental .local/catalog/full .local/catalog/next
dotnet run --project SongSuggestCore/SongSuggestCore.InitialDataTool -c Release -- catalog full SmartSongSuggest/TaohSongSuggest/Configuration/InitialData/RankedCatalog .local/catalog/replay --replay .local/catalog/full.work/capture
```

Both modes read both ranked pools. Full checks every version against BeatSaver in batches of up to 50 hashes. Incremental checks additions and missing filter values. A missing version is confirmed by a single-hash lookup. Review `report.json` for changes, unresolved metadata and service requests. `SongLibrary.meta` identifies the verified JSON by its SHA-256. An unchanged snapshot retains its revision and generation date.

Supply the previous verified directory as input. For a first import from a copy of a legacy SongLibrary without a manifest, add `--legacy-input`. To resume an interrupted full export, rerun with the same input and output. The sibling `.work` directory holds per-version checkpoints, API captures and failure diagnostics. A completed candidate appears at the output path only after Core validates it.

The [ranked catalog workflow](https://github.com/Knoot/SmartSongSuggest/actions/workflows/ranked-catalog.yml) runs in `Knoot/SmartSongSuggest`. Its read-only verification job checks out `Knoot/SongSuggestCore:master` by default and records the resolved commit in the run summary and in `core-commit.txt` alongside the review artifact. Supply that full SHA at dispatch to repeat a run with the same exporter.

Scheduled runs publish daily at 22:37 UTC, using a full export on the first day of each month and an incremental export on other days. Manual runs publish when `publish` is selected. Only the publication job has write access. It commits a changed `SongLibrary.meta` and `SongLibrary.json` together to `master:TaohSongSuggest/Configuration/InitialData/RankedCatalog`, which supplies both the next export's seed and the client's downloads. It verifies both public files even when the export is unchanged.

## Legacy BeatSaver metadata command

Single-hash lookups are spaced at least one second apart per downloader, including
in full-throttle mode. This is a conservative client policy, not a documented server
quota. HTTP 429 retries the same hash up to three times, respecting `Retry-After`
(seconds or HTTP-date), or waiting 30/60/120 seconds when the header is absent or
invalid. A persistent 429 or a requested wait longer than ten minutes stops the
update rather than silently skipping the remaining metadata. Other errors still
log details and skip the affected hash. An interrupted metadata pass may need to
be run again; it is saved at the end of the pass.

## BeatLeader PPv4.1

Core 2.5.0 / UI 2.3.0 use model `ppv4.1-2026-11-05`, pinned to RatingAPI
`48cc07c61dd57a99d872c20b3df9085ffe9ba494` and website
`12415e959374f1813120fd67b9889ee3054e715e`. The October PPv4 model is obsolete;
updating only the ratings without updating Core is not compatible.
The model change rejects old dataset manifests and pending checkpoints even if
their server timestamp matches. Old BL user PP requires a successful full refresh;
Local accuracy, modifiers and dates, and SS/Acc caches are preserved.

To explicitly generate a standalone PPv4 dataset:

```powershell
dotnet run --project .\SongSuggestCore\SongSuggestCore.InitialDataTool -- `
  --initial-data-dir .\SmartSongSuggest\TaohSongSuggest\Configuration\InitialData `
  --beatleader --large-song-library-update
```

This downloads the noMods population and complete PPv4 inputs using ranked
leaderboard pages of 100 difficulties (about 40 requests for 3968 difficulties,
instead of one request per difficulty). Progress includes the page number.
Page numbers, totals, lengths, duplicate IDs, required inputs and snapshot ratings
are validated before commit. At most five missing difficulties may use individual
requests; a larger gap aborts the update instead of starting a mass fallback.
Pending metadata is saved after each page. An interrupted partial traversal restarts
at page one to avoid skipping records if ordering changed; a fully traversed
checkpoint can be reused for the same server revision. Old partial checkpoints
are not reused. `--force-beatleader` rebuilds everything. A changed server revision
requires a new consistent snapshot; never override a snapshot/rating mismatch.

The game client loads the ranked catalog at startup. The first request that needs
BL player or recommendation data loads a verified local generation or downloads one.
With automatic BL updates enabled it also checks an existing generation on first use.
A failed download can be retried on the next request.

The persistent output contains `BeatLeaderDataset.meta` and immutable generations
in `BeatLeaderData/<generation>/` (ratings, population, and source songs). The
manifest is committed last and contains SHA-256 hashes. A derived
`BeatLeaderLeaderboard.json` is also generated for the existing recommendation
algorithm. These files are no longer stored in the tool's temporary directory.
The release ZIP contains the starter ranked catalog. BL generations belong to the runtime cache.
Before commit, the updater compares computed stars and official PP on reference
maps and samples top/middle/bottom supported population profiles. Each sampled
profile must contain unchanged results agreeing with its snapshot, and its live
results must agree with the local formula. Improvements after the snapshot are
allowed, but no matching reference results aborts the update. This is a sample
check, not a full audit of every population score.

The first successful export of a new PP model automatically uses a major song-library bump.
Later runs use the requested normal version policy.

Existing BL user PP caches are invalidated once per model/context/dataset revision
and downloaded transactionally in noMods. Local accuracy/history is preserved.
All new Local/Session PP calculations run offline with the installed map metadata;
no PPv3 formula or fallback exists. Missing required data produces a visible error
instead of a silently reduced playlist. Old local empty-modifier records retain
their historical assumed-noMods meaning; new records capture actual modifiers.

## Regression Checks

```powershell
dotnet run --project .\SongSuggestCore\SongSuggestCore.Tests -c Release
```

Add `-- --live` to additionally verify the difficulty DTO and PP values against
the current BeatLeader API. This uses network requests; the default run is offline.

The API may report tiny negative `sliderPercentage` residuals for zero-slider
maps (for example, `-2.792416E-08` on `3db71x91`). Values down to `-1E-6` are
accepted unchanged for formula parity; larger negative values, missing fields,
NaN and infinity are rejected. Invalid metadata is diagnosed separately from
snapshot/live rating differences, which remain a hard error.

The dependency-free executable test project exits nonzero on failure. Fixed raw
API fixtures cover normal, short acc, speed, and tech maps at 90/95/97/98/99%.
The numerical tolerance is max(0.01 PP, official PP * 0.0001). Tests also exercise
offline Local/Session scoring, cache transactions, timestamps and file integrity.
Live production parity, a complete dataset export and in-game smoke tests are
separate release gates, not replaced by the offline suite.

The active fixtures are `Fixtures/ppv41-official.json`: eight maps including
OneSaber, 72 official values at 0/90/95/96/97/98/99/99.5/100%, with capture times
and pinned source revisions. The October `ppv4-official.json` and
`ppv4-slider-noise.json` remain historical references, not current expectations.
Refresh fixtures only against a verified compatible production formula:

```powershell
dotnet run --project .\SongSuggestCore\SongSuggestCore.Tests -c Release -- `
  --capture-fixtures .\SongSuggestCore\SongSuggestCore.Tests\Fixtures\ppv41-official.json
```

The recorder refuses formula/API differences and rating changes during capture.

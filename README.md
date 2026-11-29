# polpriser

## Requirements

Install the .NET 10 SDK (not just the runtime) from
https://dotnet.microsoft.com/en-us/download/dotnet/10.0.
On macOS, select Arm64 for Apple Silicon or x64 for Intel.

## Build and test

```sh
dotnet --list-sdks
dotnet restore polpriser.csproj
dotnet build polpriser.csproj --configuration Release --no-restore
dotnet test tests/Polpriser.Tests.csproj
```

The application and tests target `net10.0`. Release output is written to
`bin/Release/net10.0/`; GitHub Actions uses the .NET 10 SDK as well.

## GitHub Pages deployment

The reusable Build and Deploy workflow builds this repository and deploys its
`vino13.db` and `vino13.txt` files to the Pages site of the calling repository.
To run it without a personal access token, add this workflow to
`polpriser/polpriser.github.io` as `.github/workflows/build-and-deploy.yml`:

```yaml
name: Build and Deploy

on:
  schedule:
    - cron: '05 20 1 * *'
  workflow_dispatch:

permissions:
  contents: read
  pages: write
  id-token: write

jobs:
  build-and-deploy:
    uses: polpriser/polpriser/.github/workflows/build-and-deploy.yml@main
    permissions:
      contents: read
      pages: write
      id-token: write
```

In `polpriser.github.io`, enable GitHub Actions and set **Settings → Pages →
Build and deployment → Source** to **GitHub Actions**. The source repository
must be publicly readable for its code to be checked out without a token.
The schedule and manual trigger belong in the Pages repository; this source
workflow only runs when called by it.

## Download diagnostics

Run the downloader with detailed diagnostics:

```sh
dotnet run --configuration Release -- get-products-json-files --verbose
```

Verbose output includes the request URL, zero-based page number, HTTP status,
request timing, pacing delays, full server pagination metadata, first and last
product SKUs, cumulative product count, and cache file path. Compare the server's
page size and total results before assuming a high page count is incorrect.
Without `--verbose`, each page still reports its category and product counts.
Requests use ascending price order (`price-asc`) rather than relevance.
The downloader uses `/vmpws/v2/vmp/search` with `query` and
`searchTypes=product`. Wrapped `productSearchResult` responses are saved as
flat product pages so existing cache readers and `--resume` retain their format.
Matching page boundaries between the old and new endpoints has not been verified;
use a fresh download when a consistent snapshot is required.

Downloading stops when an empty page is returned. A repeated SKU or mismatched
response page number aborts the run rather than continuing an overlapping or
non-advancing pagination sequence. Diagnostics do not change request pacing.
Stop any already-running downloader before starting another instance; the
request gate is shared within a process, not between processes. Each request
is followed by a random 3-15 second interval before another request can start.
Longer retry backoffs and server `Retry-After` delays take precedence.

The shared HTTP client uses desktop Chrome headers and an explicit cookie
container retained for the lifetime of the process. Before the first uncached
product request, it fetches `https://www.vinmonopolet.no/` once to establish
session cookies. This warm-up uses the same pacing and retry rules; fully cached
downloads make no warm-up request. Cookies are not persisted between runs.
These headers do not provide a full browser environment or bypass rate limits.

## Resume a download

Continue an interrupted download using the existing files in `priser`:

```sh
dotnet run --configuration Release -- get-products-json-files --resume --verbose
```

For each category, the downloader validates consecutive cached pages starting
at page 0, restores their SKU history and product count, and starts requesting
at the first missing or malformed page. Later cached files after that gap are
refetched rather than trusted. A cached empty terminal page marks a category
complete, so it makes no requests for that category. Output labels each page
as `cache` or `HTTP`. Newly downloaded pages are saved using atomic replacement.

Use resume for a recent interrupted run. Cached pages have no expiration, and
the live catalog's price order can change between runs, including products with
equal prices. Do not resume cached pages downloaded using relevance sorting.
Overlapping SKUs
abort the download, but undetected catalog changes can still cause omissions.
Omit `--resume` to refresh all categories from page 0 for a new price snapshot.
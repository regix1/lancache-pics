# Steam PICS Depot Mappings

Automated collection of Steam depot-to-app mappings using the Product Information and Content System (PICS) via SteamKit2. Updated hourly via GitHub Actions and published to [Releases](https://github.com/regix1/lancache-pics/releases/latest).

## What is this?

Steam organizes game content into "depots" (content packages) and "apps" (games/applications). This project maintains a comprehensive depot-to-app mapping dataset including app names, types, header images, and ownership data. It's built for lancache management tools, content distribution analysis, and Steam platform research.

## Download

```bash
curl -LO https://github.com/regix1/lancache-pics/releases/latest/download/pics_depot_mappings.json
```

Or visit the [latest release](https://github.com/regix1/lancache-pics/releases/latest).

## Data Format

### `pics_depot_mappings.json`

```json
{
  "metadata": {
    "lastUpdated": "2025-10-05T14:47:46Z",
    "totalMappings": 299599,
    "version": "1.1",
    "nextUpdateDue": "2025-10-07T14:47:46Z",
    "lastChangeNumber": 31491124,
    "pendingAppIds": []
  },
  "depotMappings": {
    "1": {
      "ownerId": 70,
      "appIds": [70],
      "appNames": ["Half-Life"],
      "appTypes": ["game"],
      "appHeaderImages": ["https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/70/header.jpg"],
      "relationships": [
        {
          "sourceAppId": 70,
          "depotFromAppId": null,
          "dlcAppId": null,
          "hasPublicManifest": true,
          "manifestAppId": 70,
          "licenseAppId": 70
        }
      ],
      "discoveredAt": "2025-10-05T14:47:46Z"
    }
  }
}
```

### Fields

The file is written without indentation; the example above is indented for reading.

| Field | Description |
|-------|-------------|
| `ownerId` | Deterministic owner: the app in `depotfromapp`, or the only game that uses the depot when that app is not a game, DLC or music. Without `depotfromapp`: a game source, else a stable AppID |
| `appIds` | All apps that reference this depot. The owner is listed first |
| `appNames` | Corresponding app names |
| `appTypes` | App types: `game`, `dlc`, `application`, `demo`, `music`, `tool`, `beta`, `config`, `unknown` |
| `appHeaderImages` | Header image URL for each app: the link from PICS, or the plain `header.jpg` link when it passed the size check, else `""`. A run checks the apps without a link, and up to 5,000 plain links carried over from the last map. It does not check a link with a hash folder |
| `relationships` | Schema 1.1 per-source identities. Absent on v1 files |
| `discoveredAt` | First time the collector wrote this depot (UTC); depots already in the map when this format started keep the time of that map's last save |

`relationships[]` fields:

| Field | Description |
|-------|-------------|
| `sourceAppId` | App whose PICS record contained the depot |
| `depotFromAppId` | Shared/proxy app from `depotfromapp`, if present |
| `dlcAppId` | Entitlement marker from `dlcappid` |
| `hasPublicManifest` | Whether a public branch manifest exists |
| `manifestAppId` | AppID to request the manifest under: a usable `depotfromapp`, otherwise `sourceAppId` (including DLC apps) |
| `licenseAppId` | App the account must own (`dlcappid` if present) |

Schema 1.1 is backward compatible: v1 consumers can ignore `relationships` and keep using `ownerId` / `appIds`.
Reading is not version gated. `metadata.version` records the schema that wrote the file and nothing checks it on load;
a v1 file loads because every field 1.1 added is optional.
Public manifests whose explicit size and download size are both zero are omitted because they contain no cacheable data.
Incremental and full runs recompute `manifestAppId` and `licenseAppId` from the stored source fields, so older files
heal on the next update without a `--full` rebuild.

### Metadata

| Field | Description |
|-------|-------------|
| `lastUpdated` | When the dataset was last updated |
| `totalMappings` | Number of depot and app pairs in the file: an app counts once for each depot that lists it |
| `lastChangeNumber` | PICS change number for incremental tracking |
| `nextUpdateDue` | Always two days after `lastUpdated`. It is not a schedule |
| `pendingAppIds` | Apps a run could not fetch; the next run retries them. `[]` when none |

## How It Works

The collector connects to Steam anonymously via SteamKit2 and queries the PICS protocol for app and depot data.

### Collection Process

1. **App list retrieval** - Fetches the complete Steam app list via `IStoreService/GetAppList/v1`, which needs a Steam API key. Each page is tried 3 times
2. **PICS enumeration** - Queries `PICSGetProductInfo` in batches of 500 apps, one batch at a time. After about 40,000 apps in one anonymous session, Steam keeps answering but leaves out every app's depots, so the collector logs in again every 25,000 apps, and again when a batch and Counter-Strike 2 (app 730) both come back without depots. A batch is tried 3 times. When it still fails and Counter-Strike 2 answers, the collector asks again in smaller parts and leaves out only the apps that Steam cannot answer for. The fetch stops when Counter-Strike 2 does not answer either, or at the next failure after 20 such apps. An answer that names the hash of an app's text but leaves the text out is asked for again on a new session too. An app that never gets its text is left out without counting toward those 20, and is carried forward in `pendingAppIds`. An app without a hash holds nothing at Steam and counts as read. An incremental run that started from a map with depots also sends no new request after 35 minutes. It saves what it has and carries the other apps forward in `pendingAppIds`. A full run, or a run whose starting map held no depots, saves nothing when it did not reach every app; a left-out app does not count as not reached
3. **Data extraction** - For each app, extracts depot IDs, depot ownership (`depotfromapp`), app type, app name, and header image URL from PICS KeyValue data
4. **DLC discovery** - Reads `listofdlc` from both `common` and `extended` so DLC is found whichever section Steam used
5. **Output** - Writes `pics_depot_mappings.json` to `output/` and uploads to GitHub Releases

### Update Modes

| Mode | Schedule | Description |
|------|----------|-------------|
| **Incremental** | Every hour | Fetches only changes since last `lastChangeNumber` |
| **Full** | Sundays at 04:30 UTC | Rebuilds the entire dataset from all active apps, plus every app the latest release knew. Keeps what that release knew of an app that Steam cannot answer for |

An incremental run starts from the latest release's file. A run whose depot data matches that release publishes nothing; its change number and pending apps are kept in the Actions cache, and the next run applies them on top of the same release's file. An incremental run never removes a depot. When an app that it read no longer lists a depot and another app does, it takes the depot off the first app and chooses the owner again, so a depot that moved to another game names that game. When an app newly lists a depot, the run also reads the other apps that the map has for it, except where the depot is lent through `depotfromapp`. A depot that no other app lists stays under its old app until another app lists it or until the next full run. A full run rebuilds every mapping. It takes the app IDs from the latest release, so delisted games that Steam's app list leaves out are still asked about, and it keeps what that release knew of an app that Steam cannot answer for.

The workflow refuses to publish a map with more than 5% fewer depots than the latest release, or a first map with fewer than 200,000, since a short map means Steam cut the run off. It only creates a new release when the depot data differs from the latest release; the timestamps are left out of that comparison. An incremental run also publishes nothing while a full run is in progress, or when the latest release is no longer the one it started from; the next incremental run brings its changes. After a new release, the workflow deletes releases beyond the newest 50, at most 100 per run. It also deletes the drafts that its own earlier runs left behind more than an hour ago, at most 50 per run, and never a person's draft. Download from `releases/latest`, which always points at the newest one.

The workflow also passes `extra-depots.txt` to every run. It lists depots whose apps Steam leaves out of `IStoreService/GetAppList`, such as Fall Guys, so a normal run never asks about them. Add a depot there when a known game is missing from the map.

## Run Locally

```bash
git clone https://github.com/regix1/lancache-pics.git
cd lancache-pics/PicsDataCollector

# Steam API key for the app list
export STEAM_API_KEY="YOUR_KEY_HERE"

dotnet run                                    # auto-detect mode
dotnet run -- --incremental                   # incremental update
dotnet run -- --full                          # full rebuild
dotnet run -- --resolve-depots 123,456        # re-resolve specific depots
dotnet run -- --resolve-depots-file depots.txt # re-resolve depots from file
```

### CLI Arguments

| Argument | Description |
|----------|-------------|
| `--incremental` | Only fetch changes since last PICS change number |
| `--full` | Full enumeration of all active apps |
| `--resolve-depots <ids>` | Comma-separated depot IDs to re-resolve |
| `--resolve-depots-file <path>` | File with one depot ID per line to re-resolve |

No arguments defaults to auto-detection: incremental if existing data is found, full otherwise.

## GitHub Actions Setup

1. Add your Steam API key as a repository secret:
   - **Settings** > **Secrets and variables** > **Actions**
   - Add secret: `STEAM_KEY` = your Steam API key (from [steamcommunity.com/dev/apikey](https://steamcommunity.com/dev/apikey))

2. The workflow runs automatically on schedule. To trigger manually:
   - Go to [Actions](https://github.com/regix1/lancache-pics/actions)
   - Select **Update PICS Depot Mappings**
   - Click **Run workflow** and choose `incremental` or `full`

### Workflow Details

- **Concurrency**: full runs and incremental runs queue separately, so an incremental run never pushes out a waiting full run, and no run cancels one in progress. A full run and an incremental run can overlap; only the full run publishes then
- **Timeouts**: collector 60 minutes (incremental) or 240 minutes (full); publishing 20 minutes, with 180 seconds for each upload try and 30 seconds for each other GitHub call; cleanup 10 minutes, which never fails the run; checkout, setup, restore, build and download 10 minutes each
- **Change detection**: SHA-256 of the depot data, without `metadata` and `discoveredAt`, compared against the latest release asset
- **Releases**: tagged `v{YYYY.MM.DD-HHmmss}`, with an even last digit for a full run and an odd one for an incremental run; only created when data changes and no other run got ahead; the newest 50 are kept

## Technical Details

- **Runtime**: .NET 10.0
- **Steam connection**: Anonymous login via SteamKit2 (no credentials required for PICS data), renewed every 25,000 apps
- **Batch size**: 500 apps per PICS request, one batch at a time, 50ms between batches
- **Header images**: Reads the `header_image` path from the PICS `common` section, English first and else the first other language, keeping its hash folder (`<hash>/header.jpg`). Newer games keep their picture only under that folder: the plain `header.jpg` link returns 404, a gray placeholder, or older art. Links use `shared.akamai.steamstatic.com` only. An app with no PICS link gets the plain link only when the picture server answers with at least 5,000 bytes; otherwise its entry is `""`. A plain link carried over from the last map goes when the server answers 404, 410 or fewer bytes, and stays when the server gives any other status or no answer. The whole check takes at most 5 minutes
- **Dependencies**: [SteamKit2](https://github.com/SteamRE/SteamKit)

## Related Projects

- [SteamKit2](https://github.com/SteamRE/SteamKit) - .NET library for Valve's Steam network
- [SteamDatabase](https://steamdb.info/) - Steam database tracking
- [Lancache](https://lancache.net/) - LAN cache for game downloads

## License

Provided as-is for community use. Steam data belongs to Valve Corporation.

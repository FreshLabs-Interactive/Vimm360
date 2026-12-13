# Vimm360: browse and install from Vimm's Lair on your Xbox 360

Two parts that work together:

| Part | Runs on | What it does |
|---|---|---|
| **Vimm Browser** (`xbox/VimmBrowser`) | Xbox 360 (Aurora utility script, Lua) | Browse by letter, search, pick a version or disc, watch progress, install |
| **VimmBridge** (`server/VimmBridge`) | A PC on the same network (C# / .NET 8) | Talks to vimm.net, downloads, unpacks, converts discs to Games on Demand, serves the files to the Xbox |

```
 Xbox 360 (Aurora)                 PC: VimmBridge                         vimm.net
 ───────────────────               ─────────────────────────              ─────────
 Vimm Browser script  ──LAN http──▶ lists / search (HttpClient)  ──https──▶ Vault lists
                                    opens the game page in YOUR   ──https──▶ game page:
                                    browser; picks the file up               you tick the check
                                    from your Downloads folder               and press Download
                                    7z extract → iso2god → GOD
 installs files      ◀──LAN http── /f/{job}/{n}  (finished files)
 to Content\0000000000000000\
```

### Why a PC is involved

The Xbox 360 can't do this alone, for two reasons:

1. **Its TLS is too old** for modern HTTPS sites like vimm.net.
2. **Vimm's game pages and downloads sit behind Cloudflare's "are you human" check.** Cloudflare rejects that check in any browser that's being remote-controlled, even when a person ticks the box. So VimmBridge doesn't control a browser. When you pick a game on the Xbox, it opens the game page in your normal browser on the PC. You tick the box if asked, choose the version or disc, and press Download. VimmBridge sees the file land in your Downloads folder and takes it from there. Nothing here tries to get around the check.

The PC also converts disc images to **Games on Demand**. Xbox 360 drives use FATX, which can't hold a file over 4 GB, and most disc ISOs are bigger than that. Aurora's own extractor also breaks on large 7z files.

---

## Requirements

**Xbox 360:** a console that can run homebrew (RGH/JTAG, or BadUpdate/ABadAvatar), with the **Aurora** dashboard (0.7b or newer) and a network connection.

**PC** (Windows, macOS or Linux):
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- **Microsoft Edge** (the default in `appsettings.json`), or any browser: set `Browser.OpenWith` to `chrome`, or leave it empty for your default browser.
- **iso2god** from https://github.com/iliazeus/iso2god-rs/releases. Needed for disc games (Xbox 360 and original Xbox); XBLA/digital games don't need it.
- *Optional:* [7-Zip](https://www.7-zip.org). Much faster for multi-GB archives; without it a built-in extractor is used.
- Free disk space of roughly 2–3× the largest game you'll download (archive + ISO + converted output; intermediates are deleted afterwards).

---

## Setup

### 1. PC: VimmBridge

1. Put `iso2god.exe` (or `iso2god` on Linux/macOS) in `server/VimmBridge/tools/`.
2. Start it:
   - Windows: double-click `server/Start-VimmBridge.bat`
   - Any OS: `dotnet run -c Release --project server/VimmBridge`
3. The console window prints the address to use on the Xbox, for example:
   ```
   VimmBridge is running. Enter one of these in the Xbox script's Settings > Server address:
      192.168.1.20:8360
   iso2god: C:\...\tools\iso2god.exe
   ```
4. On Windows, allow VimmBridge through the firewall when asked (private networks). Port **8360** must be reachable from the Xbox.
5. Leave it running. Open `http://localhost:8360` in a browser on the PC to see the status of each download.

**Each download needs you at the PC for a few seconds.** When you pick a game on the Xbox, its Vimm page opens in Edge on the PC. Tick the "human" box if it appears, choose the version or disc, and press **Download**. Leave Edge saving to your normal Downloads folder (if Edge asks where to save each file, save it there). VimmBridge moves the file out of Downloads when it's done, then the Xbox shows the progress and installs it.

**Want a single .exe instead of `dotnet run`?**
`dotnet publish server/VimmBridge -c Release -r win-x64 --self-contained -o VimmBridge-win` then run `VimmBridge-win\VimmBridge.exe` (copy `iso2god.exe` into `VimmBridge-win\tools\`).

### 2. Xbox 360: Vimm Browser script

1. Copy the whole `xbox/VimmBrowser` folder to
   **`Hdd1:\Aurora\User\Scripts\Utility\VimmBrowser\`**
   (FTP to Aurora's built-in FTP server, or a USB stick plus Aurora's file manager).
2. In Aurora: press **Back → Scripts → Vimm Browser**.
3. On first run, enter the address VimmBridge printed (e.g. `192.168.1.20:8360`).

### 3. Aurora: make sure installed games show up

Games on Demand and XBLA titles go to `<drive>\Content\0000000000000000\`. If that folder isn't already one of Aurora's scan paths, add it: **Settings → Content → Manage Paths → Add**, choose `Content\0000000000000000` on your drive, with a scan depth of 2 or more. The script asks Aurora to refresh its list when it closes.

---

## Using it

- **Browse Xbox 360 (Discs) / (Digital / XBLA) / Original Xbox** → pick a letter → pick a game. Long letters have *Next page >>*.
- **Search …** → type at least 3 letters.
- Picking a game and choosing **Open on PC** opens its Vimm page in your browser on the PC. Choose the version or disc there and press Download.
- **Download**: once it starts, choose **Keep using my Xbox** to go back to whatever you were doing (browse, play a game, or close the script), or **Watch progress here** to stay on the progress screen.
- **Knowing when it's done:** watch the PC. Your browser shows the download finishing, and the VimmBridge window prints `==> READY: <game>` once it's extracted and converted (or `==> FAILED: …`). The status page at `http://localhost:8360` shows the same.
- When a download is ready, Vimm Browser asks **"Install it now?"** with **OK** or **Not right now**. It asks as soon as you're back in the script, or the next time you open it. *Not right now* leaves the game on the PC; you'll be asked again on your next visit, or install it any time from **Downloads on PC**.
- **Install**: when it's ready, the Xbox pulls the files over the network and installs them to your chosen drive. If an install gets interrupted, run it again from **Downloads on PC** and it resumes, skipping files already in place.
- **Downloads on PC**: everything queued, in progress, ready or failed. Install, cancel or delete from there.
- **Settings**: server address, install drive (HDD or USB), whether to delete the PC copy after installing, and a connection test.

Multi-disc games list each disc separately. Install each disc; Aurora groups them.

### Original Xbox games

They work the same way: browse **Original Xbox**, download on the PC, install from the Xbox. iso2god turns the disc image (a full disc image or a trimmed XISO) into the Games on Demand format the 360 uses for original Xbox games, and the Xbox installs it to `Content\0000000000000000\<TitleID>\00005000\`.

To actually play them, the console needs a one-time setup that Vimm Browser can't do for you:

- **The original Xbox emulator** has to be on the hard drive's backward-compatibility partition. Microsoft only puts it there when it formats a drive at the factory, so a replacement or custom HDD usually doesn't have it. Tools such as FATXplorer can restore it.
- **Games Microsoft never approved** for backward compatibility need the "hacked" compatibility files, which remove Microsoft's whitelist. Officially supported games work with the normal emulator.
- **Not every game runs well.** ConsoleMods keeps a community compatibility list: https://consolemods.org/wiki/Xbox_360:Original_Xbox_Games_Compatibility_List

If an original Xbox game doesn't show up in Aurora after installing, check that `Content\0000000000000000` is one of Aurora's scan paths, as for 360 games.

**Speed:** the PC downloads at whatever Vimm allows. The Xbox then pulls files at roughly 5–10 MB/s on wired 100 Mbit Ethernet, so a 7 GB game takes about 15–25 minutes to install. Wired is much faster than Wi-Fi.

---

**How the download percentage is known:** in Manual mode your browser does the download, so VimmBridge reads the archive's own header as soon as the first bytes arrive. A .7z gives its exact size, and a .zip gives a close estimate. If neither is available (rare), you see how much has downloaded but no percentage.

## Configuration (`server/VimmBridge/appsettings.json`)

| Setting | Default | Meaning |
|---|---|---|
| `Urls` | `http://0.0.0.0:8360` | Address and port VimmBridge listens on |
| `WorkDir` | `VimmBridgeData` | Downloads, conversions, browser profile |
| `Iso2GodPath` | *(auto)* | Path to iso2god; auto-detected in `tools/`, the app folder, or PATH |
| `SevenZipPath` | *(auto)* | Path to 7z; auto-detected, or the built-in extractor is used |
| `TrimIso` | `true` | Pass `--trim` to iso2god (smaller install, same game) |
| `KeepOriginalDownload` | `false` | Keep the .7z/.iso on the PC after converting |
| `ListCacheMinutes` | `30` | How long Vimm list/search pages are cached |
| `Systems` | Xbox360, X360-D, Xbox | Which Vault sections appear on the Xbox |
| `Browser.Mode` | `Manual` | `Manual`: pages open in your browser and you press Download. `Automated`: VimmBridge drives a browser itself, which Cloudflare usually rejects on Vimm |
| `Browser.OpenWith` | `msedge` | Browser for game pages: `msedge`, `chrome`, a full path, or `""` for your default browser |
| `Browser.DownloadsFolder` | *(your Downloads)* | Where your browser saves files, if you changed it |
| `Browser.Channel`, `Headless`, `PageTimeoutSeconds` | | Automated mode only |

---

## Troubleshooting

| Problem | Fix |
|---|---|
| Xbox says it can't reach VimmBridge | Same network? Correct IP? Firewall allowing port 8360? Use *Settings → Test connection*. Try opening `http://<pc-ip>:8360` from a phone. |
| The human check fails when you tick it | Make sure `Browser.Mode` is `Manual` (an automated browser always fails it). Then try in a normal Edge window with no VPN, and with extensions such as ad blockers paused for vimm.net. |
| Xbox stuck on "Waiting for you on the PC" after the download finished | Your browser saves somewhere other than your Downloads folder. Set `Browser.DownloadsFolder` to that folder. Only .7z, .zip, .rar and .iso files are picked up. |
| The game page didn't open on the PC | Check `Browser.OpenWith` (`msedge` needs Edge installed), or set it to `""` for your default browser. |
| Vimm won't start a second download | Vimm allows one download at a time per connection. Let the current one finish first. |
| "iso2god wasn't found on the PC" | Put iso2god in `server/VimmBridge/tools/` and restart VimmBridge. The job fails before downloading, so no time is lost. |
| Game installed but not in Aurora | Add `Content\0000000000000000` as a scan path (setup step 3), then rescan. |
| "Install paused: Aurora is still holding the B button press" | Pressing B on a progress screen can stay "held" for the rest of that script session, and downloads get cut off while it is. Close Vimm Browser and open it again; it offers the install and carries on where it stopped. |
| An install fails or the script shows an error | Open **`VimmBridgeData\vimmbridge.log`** on the PC, in the VimmBridge folder (VimmBridge prints the full path when it starts). The Xbox script copies its own log there, so it has both sides: every file transfer, every failed attempt with what Aurora returned, and any script error with the exact line. Re-running the install from *Downloads on PC* resumes it. |

---

**Logs:**
- **On the PC (start here):** `VimmBridgeData\vimmbridge.log` in the VimmBridge folder. It holds the server's log plus everything the Xbox script logs.
- **On the Xbox:** `VimmBrowser.log` next to the script, normally `Hdd1:\Aurora\User\Scripts\Utility\VimmBrowser\`. The error box shows the exact path.
- **Aurora's own log:** `Game:\Data\Logs\Debug.log` (`Game:` is Aurora's folder, so usually `Hdd1:\Aurora\Data\Logs\`). `Debug.log.last` is the previous session.

Script errors are caught and shown with their real message rather than Aurora's generic "error in the script".

## For developers

**Text protocol (PC → Xbox).** Every `/x/` reply is plain text. Line 1 is `OK`, `PENDING<TAB>message` or `ERR<TAB>message`. Records follow, one per line with TAB-separated fields. The last line is always `END`, because Aurora's `Http.Get` can leave stray bytes after the body.

| Endpoint | Returns |
|---|---|
| `/x/ping`, `/x/systems` | health check; vault sections |
| `/x/list?system=&section=&page=` | `id, title, region, version, rating, tag`, plus `MORE` if there is a next page |
| `/x/search?system=&q=&page=` | same as list |
| `/x/inspect?id=&system=` | `PENDING` while the PC reads the page, then `TITLE` and `MEDIA index, label, size` |
| `/x/start?id=&media=&system=` | job id |
| `/x/job?id=`, `/x/jobs` | `id, state, percent, title, version, message` |
| `/x/manifest?id=` | `index, CONTENT or GAMES, relative path, size` |
| `/f/{job}/{index}` | the file (supports Range) |
| `/x/cancel?id=`, `/x/remove?id=` | |

**Server code** (`server/VimmBridge`):
- `VimmCatalog.cs`: list and search fetching and parsing
- `ManualDownload.cs`: opens pages in your browser, watches the Downloads folder
- `BrowserSession.cs`: Automated mode (Playwright)
- `Packager.cs`: extraction, ISO→GOD, STFS placement
- `JobManager.cs`: queue and persistence
- `Program.cs`: endpoints

**Tests:** `dotnet test server` runs parser tests against real pages saved from vimm.net (`VimmBridge.Tests/Fixtures`). If Vimm changes its HTML, re-save a page there and the tests show what broke.

**What was tested:** the parsers against live vimm.net pages, the Downloads-folder watcher (Edge/Chrome `.crdownload` files, Firefox's `.part` placeholder, files already in the folder, unrelated downloads), and the full flow end to end in both modes. That end-to-end run used a local mock of Vimm's game page, which included a human-check step, the download form and the acknowledgement step, plus a stand-in `iso2god` and a mock of Aurora's Lua API running the real `Main.lua`. It covered browse, search, paging, version choice, download, both extractors, GOD and XBLA placement, install to HDD and USB, resuming an install, cancelling, error messages and restart persistence. It has not yet run on a physical Xbox or against Vimm's real game pages, so the first real run is the one to watch.

---

## Please be fair to Vimm's Lair

Only download games you own. VimmBridge deliberately has no "download everything" mode: it fetches one game at a time, spaces out its list requests, and caches lists. Vimm's Lair is run by one person and funded by ads, so consider visiting the site or supporting it directly.

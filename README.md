<p align="center">
  <img src="xbox/VimmBrowser/icon.png" alt="VIMM" width="240">   
</p>

# Vimm360: browse and install OG Xbox and Xbox 360 games from Vimm's Lair on your RGH Xbox 360.

Two parts that work together:

| Part | Runs on | What it does |
|---|---|---|
| **Vimm Browser** | Xbox 360 (Aurora utility script, Lua) | Browse by letter, search, pick a version or disc, watch progress, install |
| **VimmBridge** | A PC on the same network (C# / .NET 8) | Talks to vimm.net, downloads, unpacks, converts discs to Games on Demand, serves the files to the Xbox |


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

1. Put `iso2god.exe` in `VimmBridge-win/tools/`.
2. Start it:
   - Double-click `VimmBridge-win/VimmBridge.exe` or the provided shortcut .lnk file.
3. The console window prints the address to use on the Xbox, for example:
   ```
   VimmBridge is running. Enter one of these in the Xbox script's Settings > Server address:
      192.168.1.20:8360
   iso2god: C:\...\tools\iso2god.exe
   ```
4. On Windows, allow VimmBridge through the firewall when asked (private networks). Port **8360** must be reachable from the Xbox.
5. Leave it running. Open `http://localhost:8360` in a browser on the PC to see the status of each download.

**Each download needs you at the PC for a few seconds.** When you pick a game on the Xbox, its Vimm page opens in Edge on the PC. Tick the "human" box if it appears, choose the version or disc, and press **Download**. Leave Edge saving to your normal Downloads folder (if Edge asks where to save each file, save it there). VimmBridge moves the file out of Downloads when it's done, then the Xbox shows the progress and installs it.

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

My **Xefu Spoof** Aurora script [Xefu Spoof]([https://www.7-zip.org](https://github.com/FreshLabs-Interactive/XefuSpoof/releases/download/v1.0/XefuSpoofv1.0.zip))  will help you out after you install the (xefu) compatibility files.

- **The original Xbox emulator** has to be on the hard drive's backward-compatibility partition. Microsoft only puts it there when it formats a drive at the factory, so a replacement or custom HDD usually doesn't have it. Tools such as FATXplorer can restore it.
- **Games Microsoft never approved** for backward compatibility need the "hacked" compatibility files, which remove Microsoft's whitelist. Officially supported games work with the normal emulator.
- **Not every game runs well.** ConsoleMods keeps a community compatibility list: https://consolemods.org/wiki/Xbox_360:Original_Xbox_Games_Compatibility_List

If an original Xbox game doesn't show up in Aurora after installing, check that `Content\0000000000000000` is one of Aurora's scan paths, as for 360 games.

**Speed:** the PC downloads at whatever Vimm allows. The Xbox then pulls files at roughly 5–10 MB/s on wired 100 Mbit Ethernet, so a 7 GB game takes about 15–25 minutes to install. Wired is much faster than Wi-Fi.

---

**How the download percentage is known:** in Manual mode your browser does the download, so VimmBridge reads the archive's own header as soon as the first bytes arrive. A .7z gives its exact size, and a .zip gives a close estimate. If neither is available (rare), you see how much has downloaded but no percentage.

### Choosing the emulator (xefu) for each original Xbox game

The 360's original Xbox emulator comes in several versions (`xefu.xex` through `xefu7b.xex`, the Xbox One builds `xefu2019` / `xefu2021a-c`, and the Config Loader `xefu7`). Games run best on different ones, but the console uses one setting for all of them. The **Xefu Spoof** script switches that setting. 

1. Run **Xefu Spoof** (Back → Scripts → Xefu Spoof). It does its usual checks and backup first.
2. It asks **Which game are you playing?** and lists every original Xbox game installed as a package on any drive, by name. Choose *not listed* to go straight to the normal list.
3. Xefu Spoof's usual list appears, with the **recommended version for that game at the top**, along with the reason, so pressing A takes it. The same version is marked "(recommended for this game)" further down, and everything else is still there to pick instead.
4. Start the game from Aurora as usual.

The setting stays until you change it, so run Xefu Spoof whenever you switch to a different original Xbox game.

#### Plugins off for original Xbox games

On some consoles original Xbox games stop with **"fatal crash intercepted"** while any Dashlaunch plugin is loaded. Plugins load once, when the console starts, so Xefu Spoof can restart the console without them:

1. After you pick the xefu, if `launch.ini` lists plugins, Xefu Spoof offers **Restart without plugins**. It saves your `launch.ini` as `launch_with_plugins.ini` next to it, blanks the `pluginN =` lines (nothing else changes), and restarts the console. Then you can start the game from Aurora.
2. While plugins are off, Xefu Spoof opens with **Plugins are off**. Choose **Pick a game** to set up another original Xbox game; no restart is needed.
3. When you're done, run Xefu Spoof and choose **Plugins on + restart**, or **Plugins on at next start** to have them back the next time you turn the console on. The plugin lines are copied back from `launch_with_plugins.ini`, which is then deleted. Any other setting you changed in Dashlaunch meanwhile is kept.

If anything goes wrong, your full original is `launch_with_plugins.ini` in the root of the drive holding `launch.ini` (usually the hard drive). Rename it to `launch.ini` over FTP to put everything back. Xefu Spoof uses the `launch.ini` Dashlaunch uses: on a USB drive if there is one, otherwise the hard drive.

**Installing it:** copy the whole `XefuSpoof` folder over `Hdd1:\Aurora\User\Scripts\Utility\XefuSpoof\`. 

- **Where the recommendations come from:** `XefuList.lua`, 567 games by Title ID. It comes from NetDisc360's list (MIT license, see `XefuList-LICENSE.txt`), which was built from the ConsoleMods compatibility list (October 2026). A game is given a version only when that version runs it at least "in-game" and better than the console's default; games not on the list are recommended the default. If the recommended version isn't on your console, the top entry says so and offers the default.
- **What it needs:** the xefu files from the Hacked Xefu Pack in `Hddx:\Compatibility`, as before. Games recommended "xefu7 with Config Loader" also need the pack's game configs installed as the pack describes.
- **What else changed in Xefu Spoof:** apart from the game question, the recommendations and the plugin switch, the notification names the game. Xefu Spoof's generic "(recommended)" on the Config Loader entry only appears when no game is chosen. The parental-control check no longer stops the script if it can't read its file. Switching works exactly as before.
- **Why it isn't fully automatic:** picking the emulator at the moment you launch a game from Aurora's own list would need a console plugin hooked into the emulator start-up. Aurora scripts can't run at launch time.

## Configuration (`VimmBridge-win/appsettings.json`)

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
| Original Xbox game shows "fatal crash intercepted" | A Dashlaunch plugin is loaded. Run Xefu Spoofer and choose **Restart without plugins** after picking the xefu (see *Plugins off for original Xbox games*). |
| The game page didn't open on the PC | Check `Browser.OpenWith` (`msedge` needs Edge installed), or set it to `""` for your default browser. |
| Vimm won't start a second download | Vimm allows one download at a time per connection. Let the current one finish first. |
| `==> PROBLEM: … isn't iso2god-rs`, or "iso2god finished without writing anything" | The file in `tools` is a different program, often the older Iso2God Windows app. Replace it with iso2god-rs 1.6.0 or newer, renamed to `iso2god.exe`, and restart VimmBridge. Disc downloads are refused until it's fixed, so no time is wasted downloading. |
| "iso2god wasn't found on the PC" | Put iso2god in `VimmBridge-win/tools/` and restart VimmBridge. The job fails before downloading, so no time is lost. |
| Game installed but not in Aurora | Add `Content\0000000000000000` as a scan path (setup step 3), then rescan. |
| "Install paused: Aurora is still holding the B button press" | Pressing B on a progress screen can stay "held" for the rest of that script session, and downloads get cut off while it is. Close Vimm Browser and open it again; it offers the install and carries on where it stopped. |
| An install fails or the script shows an error | Open **`VimmBridgeData\vimmbridge.log`** on the PC, in the VimmBridge folder (VimmBridge prints the full path when it starts). The Xbox script copies its own log there, so it has both sides: every file transfer, every failed attempt with what Aurora returned, and any script error with the exact line. Re-running the install from *Downloads on PC* resumes it. |

---

**Logs:**
- **On the PC (start here):** `VimmBridgeData\vimmbridge.log` in the VimmBridge folder. It holds the server's log plus everything the Xbox script logs.
- **On the Xbox:** `VimmBrowser.log` next to the script, normally `Hdd1:\Aurora\User\Scripts\Utility\VimmBrowser\`. The error box shows the exact path.
- **Aurora's own log:** `Game:\Data\Logs\Debug.log` (`Game:` is Aurora's folder, so usually `Hdd1:\Aurora\Data\Logs\`). `Debug.log.last` is the previous session.


Script errors are caught and shown with their real message rather than Aurora's generic "error in the script".

---

## Please be fair to Vimm's Lair

Only download games you own. VimmBridge deliberately has no "download everything" mode: it fetches one game at a time, spaces out its list requests, and caches lists. Vimm's Lair is run by one person and funded by ads, so consider visiting the site or supporting it directly.

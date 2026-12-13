scriptTitle = "Vimm Browser"
scriptAuthor = "FreshLabs Interactive"
scriptVersion = 1
scriptDescription = "Browse Vimm's Lair and install Xbox 360 games, via the VimmBridge app on your PC."
scriptIcon = "icon.png"
scriptPermissions = { "http", "filesystem" }

--[[
  How it fits together
  --------------------
  The Xbox 360 can't load vimm.net itself (its TLS is too old, and Vimm's game pages need a
  real browser). VimmBridge runs on a PC on your network and does that part. This script
  talks to it over plain local HTTP:

    browse / search  -> lists of games
    pick a game      -> the PC opens the page and reports its versions/discs
    download         -> the PC downloads, extracts, converts discs to Games on Demand
    install          -> this script pulls the finished files and puts them in
                        <drive>\Content\0000000000000000\...  (or <drive>\Games\...)

  Server replies are plain text: first line OK / PENDING<TAB>msg / ERR<TAB>msg, then one
  record per line with TAB-separated fields, then a final "END" line.
]]

local CONFIG_FILE = "VimmBrowser.cfg"
local DOWNLOADS_REL = "Downloads"
local POLL_MS = 2000

local cfg = { server = "", drive = "Hdd1:", removeAfterInstall = "1" }
local systems = {}
local requestCounter = 0
local refreshNeeded = false

-- ---------------------------------------------------------------------------
-- Small helpers
-- ---------------------------------------------------------------------------

local function trim(s)
	return (string.gsub(s or "", "^%s*(.-)%s*$", "%1"))
end

-- Split on a single-character separator, keeping empty fields.
local function split(s, sep)
	local out = {}
	local start = 1
	while true do
		local i = string.find(s, sep, start, true)
		if i == nil then
			table.insert(out, string.sub(s, start))
			return out
		end
		table.insert(out, string.sub(s, start, i - 1))
		start = i + 1
	end
end

-- Aurora documents both Thread.Sleep and wait(); use whichever this build really has.
local function sleep(ms)
	if Thread ~= nil and type(Thread.Sleep) == "function" and pcall(Thread.Sleep, ms) then return end
	if type(wait) == "function" then pcall(wait, ms) end
end

local function formatSize(bytes)
	bytes = tonumber(bytes) or 0
	if bytes >= 1073741824 then
		return string.format("%.2f GB", bytes / 1073741824)
	elseif bytes >= 1048576 then
		return string.format("%.1f MB", bytes / 1048576)
	end
	return string.format("%.0f KB", bytes / 1024)
end

local function percent(done, total)
	if total == nil or total <= 0 then return 0 end
	local p = math.floor(done * 100 / total)
	if p < 0 then p = 0 end
	if p > 100 then p = 100 end
	return p
end

local function urlEncode(s)
	if Http ~= nil and Http.UrlEncode ~= nil then
		return Http.UrlEncode(s)
	end
	return (string.gsub(s, "[^%w%-%._~]", function(c) return string.format("%%%02X", string.byte(c)) end))
end

-- The log goes to two places:
--   * VimmBrowser.log next to this script on the Xbox
--   * the PC, into VimmBridgeData\vimmbridge.log, which is much easier to get at
-- Nothing in here may ever raise an error itself.
local LOG_FILE = "VimmBrowser.log"
local logLines = {}

local function logPath()
	local ok, base = pcall(Script.GetBasePath)
	if ok and type(base) == "string" then return base .. LOG_FILE end
	return LOG_FILE
end

local function timestamp()
	-- Aurora may not include Lua's "os" library, so never depend on it.
	local ok, t = pcall(function() return os.date("%H:%M:%S") end)
	if ok and type(t) == "string" then return t .. "  " end
	return ""
end

local function writeLogFile()
	local data = table.concat(logLines, "\r\n") .. "\r\n"
	local ok, written = pcall(FileSystem.WriteFile, logPath(), data)
	if ok and written ~= false then return end
	pcall(function()
		local f = io.open(logPath(), "wb")
		if f then f:write(data) f:close() end
	end)
end

local function log(text)
	local line = tostring(text)
	table.insert(logLines, timestamp() .. line)
	while #logLines > 400 do table.remove(logLines, 1) end
	writeLogFile()
	if cfg.server ~= "" then
		pcall(Http.Get, "http://" .. cfg.server .. "/x/log?m=" .. urlEncode(string.sub(line, 1, 800)))
	end
end

-- Aurora's "canceled" flag can stay set for the rest of the script run after you press B
-- once. Count a press only once, so an old press can't silently stop later installs.
local cancelArmed = true
local function canceled()
	if not Script.IsCanceled() then
		cancelArmed = true
		return false
	end
	if cancelArmed then
		cancelArmed = false
		log("B pressed (cancel)")
		return true
	end
	return false
end

-- Asks Aurora to rescan its game list when the script closes. Aurora's own scripts call
-- Script.RefreshListOnExit; its wiki says Script.SetRefreshListOnExit, which some builds
-- don't have. Try both and never let this fail: the game is already installed by now.
local function refreshGameListOnExit()
	for _, name in ipairs({ "RefreshListOnExit", "SetRefreshListOnExit" }) do
		local fn = Script[name]
		if type(fn) == "function" and pcall(fn, true) then return true end
	end
	log("Couldn't ask Aurora to refresh its game list; it will show the game after its next scan.")
	return false
end

local function message(title, text)
	Script.ShowMessageBox(title, text, "OK")
end

local function confirm(title, text, yes, no)
	local r = Script.ShowMessageBox(title, text, yes or "Yes", no or "No")
	return r ~= nil and not r.Canceled and r.Button == 1
end

local function popup(title, emptyText, items)
	if #items == 0 then
		-- Aurora doesn't cope well with an empty list, so say so in a message instead.
		message(title, emptyText ~= "" and emptyText or "Nothing here.")
		return nil
	end
	local r = Script.ShowPopupList(title, emptyText, items)
	if r == nil or r.Canceled or r.Selected == nil then return nil end
	return r.Selected.Key
end

-- ---------------------------------------------------------------------------
-- Settings (stored next to this script)
-- ---------------------------------------------------------------------------

local function configPath()
	return Script.GetBasePath() .. CONFIG_FILE
end

local function loadConfig()
	local data = FileSystem.ReadFile(configPath())
	if data == nil then return end
	for line in string.gmatch(data, "[^\r\n]+") do
		local k, v = string.match(line, "^%s*([%w_]+)%s*=%s*(.-)%s*$")
		if k ~= nil and cfg[k] ~= nil then cfg[k] = v end
	end
end

local function saveConfig()
	local lines = {}
	for _, k in ipairs({ "server", "drive", "removeAfterInstall" }) do
		table.insert(lines, k .. "=" .. tostring(cfg[k]))
	end
	FileSystem.WriteFile(configPath(), table.concat(lines, "\r\n") .. "\r\n")
end

local function driveRoot()
	local d = trim(cfg.drive)
	if string.sub(d, -1) ~= "\\" then d = d .. "\\" end
	return d
end

-- ---------------------------------------------------------------------------
-- Talking to VimmBridge
-- ---------------------------------------------------------------------------

-- Returns { status = "OK"|"PENDING"|"ERR", msg = string, rows = { {fields...}, ... }, more = bool }
-- or nil, errorText if the PC couldn't be reached.
local function api(path)
	if cfg.server == "" then return nil, "No server address set. Open Settings first." end
	requestCounter = requestCounter + 1
	local sep = "?"
	if string.find(path, "?", 1, true) then sep = "&" end
	local url = "http://" .. cfg.server .. path .. sep .. "_=" .. tostring(requestCounter)

	local r = Http.Get(url)
	if r == nil or r.Success ~= true or r.OutputData == nil then
		log("Request failed: " .. path)
		return nil, "Couldn't reach VimmBridge at " .. cfg.server .. ".\n\nCheck the PC app is running and the address in Settings is right."
	end

	local res = { status = "", msg = "", rows = {}, more = false }
	local first = true
	local sawEnd = false
	for line in string.gmatch(r.OutputData, "([^\n]*)\n") do
		line = string.gsub(line, "\r$", "")
		if line == "END" then sawEnd = true break end
		if first then
			first = false
			local f = split(line, "\t")
			res.status = f[1] or ""
			res.msg = f[2] or ""
		elseif line == "MORE" then
			res.more = true
		elseif line ~= "" then
			table.insert(res.rows, split(line, "\t"))
		end
	end
	if not sawEnd then
		log("Incomplete reply for " .. path)
		return nil, "Got an incomplete reply from VimmBridge. Please try again."
	end
	return res
end

-- Like api(), but shows any problem to the user and returns nil.
local function call(path)
	local res, err = api(path)
	if res == nil then
		message("Vimm Browser", err)
		return nil
	end
	if res.status == "ERR" then
		log("Server error for " .. path .. ": " .. res.msg)
		message("Vimm Browser", res.msg)
		return nil
	end
	return res
end

-- ---------------------------------------------------------------------------
-- Installing a finished download onto the Xbox
-- ---------------------------------------------------------------------------

local currentFile = { done = 0, total = 0, base = 0, all = 0 }

function VimmHttpProgress(totalSize, transferred, reason)
	local t = tonumber(transferred) or 0
	Script.SetProgress(percent(currentFile.base + t, currentFile.all))
	return 0
end

local function ensureDir(path)
	-- Create every level ("Hdd1:\Content\...\") so we don't rely on recursive creation.
	local acc = ""
	for part in string.gmatch(path, "[^\\]+") do
		acc = acc .. part .. "\\"
		if not string.find(part, ":$") and not FileSystem.FileExists(acc) then
			FileSystem.CreateDirectory(acc)
		end
	end
end

local function dirOf(path)
	return string.match(path, "^(.*\\)[^\\]*$") or path
end

local function installJob(jobId, title, alreadyConfirmed)
	local root = driveRoot()
	if not FileSystem.FileExists(root) then
		message("Install", "The drive " .. cfg.drive .. " isn't connected.\n\nPick another drive in Settings.")
		return false
	end

	local res = call("/x/manifest?id=" .. jobId)
	if res == nil then return false end

	local files = {}
	local all = 0
	for _, row in ipairs(res.rows) do
		local f = { index = row[1], root = row[2], rel = row[3], size = tonumber(row[4]) or 0 }
		if f.root == "GAMES" then
			f.dest = root .. "Games\\" .. f.rel
		else
			f.dest = root .. "Content\\0000000000000000\\" .. f.rel
		end
		all = all + f.size
		table.insert(files, f)
	end
	if #files == 0 then
		message("Install", "There's nothing to install for this download.")
		return false
	end

	if not alreadyConfirmed and not confirm("Install " .. title,
		string.format("%d file(s), %s\n\nInstall to %s now?", #files, formatSize(all), cfg.drive),
		"Install", "Cancel") then
		return false
	end

	log(string.format("Installing %s (job %s): %d file(s), %s, to %s. B-press flag set: %s",
		title, jobId, #files, formatSize(all), cfg.drive, tostring(Script.IsCanceled())))
	-- Start from an empty temp folder: a leftover from an interrupted install must not get in the way.
	pcall(FileSystem.DeleteDirectory, Script.GetBasePath() .. DOWNLOADS_REL)
	Script.CreateDirectory(DOWNLOADS_REL)
	local base = 0

	-- What Aurora handed back for a download, for the log.
	local function describe(dl)
		if type(dl) ~= "table" then return tostring(dl) end
		local parts = {}
		for k, v in pairs(dl) do
			if type(v) ~= "table" and type(v) ~= "function" and k ~= "OutputData" then
				table.insert(parts, tostring(k) .. "=" .. tostring(v))
			end
		end
		return "{" .. table.concat(parts, ", ") .. "}"
	end

	-- Downloads one file to its own new temp file (as Aurora's own Homebrew Store does) and
	-- checks its size. Returns the temp file's full path, or nil and a reason.
	local function fetch(i, f)
		local url = "http://" .. cfg.server .. "/f/" .. jobId .. "/" .. f.index
		local reason = ""
		for attempt = 1, 3 do
			if attempt > 1 then
				Script.SetStatus(string.format("Retrying file %d of %d (attempt %d of 3)...", i, #files, attempt))
				sleep(3000)
			end
			local tmpRel = DOWNLOADS_REL .. "\\" .. string.format("v%s-%s-%d.tmp", jobId, f.index, attempt)
			local ok, dl = pcall(function()
				if Http.GetEx ~= nil then return Http.GetEx(url, VimmHttpProgress, tmpRel) end
				return Http.Get(url, tmpRel)
			end)
			local tmpAbs = (ok and type(dl) == "table" and dl.OutputPath) or (Script.GetBasePath() .. tmpRel)
			if not ok then
				reason = "download error: " .. tostring(dl)
			elseif type(dl) ~= "table" or dl.Success ~= true then
				reason = "the download didn't complete"
			else
				local got = tonumber(FileSystem.GetFileSize(tmpAbs)) or -1
				if got == f.size then return tmpAbs end
				reason = string.format("only %s of %s arrived", formatSize(got), formatSize(f.size))
			end
			log(string.format("File %d (%s) attempt %d failed: %s. Aurora returned %s. B-press flag set: %s",
				i, f.rel, attempt, reason, describe(dl), tostring(Script.IsCanceled())))
			pcall(FileSystem.DeleteFile, tmpAbs)
		end
		return nil, reason
	end

	for i, f in ipairs(files) do
		if canceled() then
			message("Install", "Install stopped. Run it again from 'Downloads on PC' to pick up where it left off.")
			return false
		end

		-- Already there from an earlier, interrupted install? Skip it.
		local have = FileSystem.FileExists(f.dest) and tonumber(FileSystem.GetFileSize(f.dest)) or -1
		if have == f.size then
			log(string.format("File %d already installed, skipping: %s", i, f.rel))
		else
			Script.SetStatus(string.format("Installing %s  (file %d of %d, %s)", title, i, #files, formatSize(f.size)))
			currentFile.base = base
			currentFile.all = all
			ensureDir(dirOf(f.dest))

			local tmpAbs, reason = fetch(i, f)
			if tmpAbs == nil then
				if Script.IsCanceled() then
					-- Aurora is still holding an earlier B press, and while it does, downloads get cut off.
					message("Install paused",
						"Aurora is still holding the B button press from earlier, and that stops downloads.\n\n" ..
						"Close Vimm Browser and open it again: it will offer to install " .. title ..
						" and carry on from file " .. i .. ". Files already copied are kept.")
				else
					message("Install", string.format("Couldn't get file %d of %d from the PC (%s).\n\n" ..
						"Run the install again from 'Downloads on PC' to resume. Files already copied are kept.\n\n" ..
						"Details are on your PC in VimmBridgeData\\vimmbridge.log.", i, #files, reason))
				end
				return false
			end

			if FileSystem.FileExists(f.dest) then FileSystem.DeleteFile(f.dest) end
			local moved = FileSystem.MoveFile(tmpAbs, f.dest, true) == true
			if not moved then
				log("MoveFile failed, trying CopyFile: " .. f.dest)
				moved = FileSystem.CopyFile(tmpAbs, f.dest, true) == true
				FileSystem.DeleteFile(tmpAbs)
			end
			if not moved then
				log("Couldn't write " .. f.dest)
				message("Install", "Couldn't write to:\n" .. f.dest .. "\n\nIs the drive full? Details are on your PC in VimmBridgeData\\vimmbridge.log.")
				return false
			end
			log(string.format("File %d of %d installed: %s", i, #files, f.rel))
		end
		base = base + f.size
		Script.SetProgress(percent(base, all))
	end

	-- The game is in place. Nothing below may turn that into an error.
	log("Install complete: " .. title)
	refreshNeeded = true
	pcall(FileSystem.DeleteDirectory, Script.GetBasePath() .. DOWNLOADS_REL)
	refreshGameListOnExit()
	pcall(Script.SetStatus, "Installed " .. title)
	pcall(Script.SetProgress, 100)
	if cfg.removeAfterInstall == "1" then
		pcall(api, "/x/remove?id=" .. jobId)
	end
	message("Installed", title .. " is installed on " .. cfg.drive .. ".\n\nIt will show up in Aurora after this script closes and the game list refreshes.")
	return true
end

-- ---------------------------------------------------------------------------
-- Waiting for the PC to finish a download
-- ---------------------------------------------------------------------------

local stateNames = {
	queued = "Waiting", waitingforpc = "Waiting for you on the PC", downloading = "Downloading", extracting = "Extracting",
	converting = "Converting", ready = "Ready", failed = "Failed", canceled = "Canceled",
}

local function parseJob(row)
	return {
		id = row[1], state = row[2], pct = tonumber(row[3]) or 0,
		title = row[4] or "", label = row[5] or "", msg = row[6] or "",
	}
end

-- Returns true once the job is ready, false if it failed or the user backed out.
local function waitForJob(jobId)
	while true do
		local res, err = api("/x/job?id=" .. jobId)
		if res == nil then
			message("Vimm Browser", err)
			return false
		end
		if res.status ~= "OK" or res.rows[1] == nil then
			message("Vimm Browser", res.msg)
			return false
		end
		local j = parseJob(res.rows[1])
		Script.SetStatus((stateNames[j.state] or j.state) .. ": " .. j.msg)
		Script.SetProgress(j.pct)

		if j.state == "ready" then return true, j end
		if j.state == "failed" then
			message("Download failed", j.title .. "\n\n" .. j.msg)
			return false
		end
		if j.state == "canceled" then return false end

		if canceled() then
			if confirm("Stop waiting?",
				"The PC will keep downloading " .. j.title .. ".\nYou can install it later from 'Downloads on PC'.",
				"Keep downloading on PC", "Cancel the download") then
				return false
			end
			api("/x/cancel?id=" .. jobId)
			return false
		end
		sleep(POLL_MS)
	end
end

-- ---------------------------------------------------------------------------
-- Downloading in the background
-- ---------------------------------------------------------------------------

local offered = {}   -- finished downloads already offered during this visit to the script

-- Right after a download starts: go back to using the Xbox, or watch it here.
local function afterStart(jobId, title)
	local r = Script.ShowMessageBox("Download started",
		title .. " is downloading on your PC.\n\n" ..
		"You can carry on using your Xbox now: browse, play a game, or close this script.\n\n" ..
		"Keep an eye on the PC: the VimmBridge window says READY when it's done. Then open Vimm Browser and it will offer to install it.",
		"Keep using my Xbox", "Watch progress here")
	if r ~= nil and not r.Canceled and r.Button == 2 then
		if waitForJob(jobId) then
			offered[jobId] = true
			installJob(jobId, title)
		end
	end
end

-- Offers to install anything that finished downloading, and reports failures.
-- Runs when the script opens and each time you move between menus.
local function checkFinished()
	local res = api("/x/jobs")
	if res == nil or res.status ~= "OK" then return end
	for _, row in ipairs(res.rows) do
		local j = parseJob(row)
		if j.state == "ready" and not offered[j.id] then
			offered[j.id] = true
			log("Offering install of " .. j.title)
			if confirm("Download complete",
				j.title .. " is downloaded and ready to install on " .. cfg.drive .. ".\n\nInstall it now?",
				"OK", "Not right now") then
				installJob(j.id, j.title, true)
			end
		elseif j.state == "failed" and not offered[j.id] then
			offered[j.id] = true
			if confirm("Download failed", j.title .. "\n\n" .. j.msg, "Remove from list", "Keep it") then
				api("/x/remove?id=" .. j.id)
			end
		end
	end
end

-- ---------------------------------------------------------------------------
-- Game page: pick a version/disc and download it
-- ---------------------------------------------------------------------------

local function openGame(system, gameId, listTitle)
	Script.SetStatus("Asking the PC to open " .. listTitle .. "...")
	Script.SetProgress(0)
	local res
	while true do
		local r, err = api("/x/inspect?id=" .. gameId .. "&system=" .. urlEncode(system))
		if r == nil then message("Vimm Browser", err) return end
		if r.status == "ERR" then message(listTitle, r.msg) return end
		if r.status == "OK" then res = r break end
		Script.SetStatus(r.msg)
		if canceled() then return end
		sleep(POLL_MS)
	end

	-- Manual mode: the page opens in the normal browser on the PC, where you pass Vimm's
	-- human check and press Download yourself. VimmBridge does the rest.
	for _, row in ipairs(res.rows) do
		if row[1] == "MANUAL" then
			if not confirm("Download " .. listTitle,
				"The game's page will open on your PC.\n\n" ..
				"On the PC: tick the 'human' check if asked, choose the version or disc, and press Download.\n\n" ..
				"VimmBridge picks the file up from your Downloads folder, and this Xbox then installs it to " .. cfg.drive .. ".",
				"Open on PC", "Cancel") then
				return
			end
			local s = call("/x/start?id=" .. gameId .. "&media=-1&system=" .. urlEncode(system) .. "&title=" .. urlEncode(listTitle))
			if s == nil or s.rows[1] == nil then return end
			afterStart(s.rows[1][1], listTitle)
			return
		end
	end

	local title = listTitle
	local media = {}
	local labels = {}
	for _, row in ipairs(res.rows) do
		if row[1] == "TITLE" then
			title = row[2]
		elseif row[1] == "MEDIA" then
			table.insert(media, { index = row[2], label = row[3], size = row[4] or "" })
			local text = row[3]
			if row[4] ~= nil and row[4] ~= "" then text = text .. "   (" .. row[4] .. ")" end
			table.insert(labels, text)
		end
	end

	local pick = popup(title, "No downloads for this game", labels)
	if pick == nil then return end
	local m = media[pick]

	if not confirm("Download " .. title,
		m.label .. "\nSize: " .. (m.size ~= "" and m.size or "unknown") ..
		"\n\nThe PC downloads and prepares it, then this Xbox installs it to " .. cfg.drive ..
		".\nYou can keep using your Xbox while it downloads.",
		"Download", "Cancel") then
		return
	end

	local s = call("/x/start?id=" .. gameId .. "&media=" .. m.index .. "&system=" .. urlEncode(system))
	if s == nil or s.rows[1] == nil then return end
	afterStart(s.rows[1][1], title)
end

-- ---------------------------------------------------------------------------
-- Lists: browse by letter, search, downloads on the PC
-- ---------------------------------------------------------------------------

local function gameLabel(row)
	-- row: id, title, region, version, rating, tag
	local text = row[2]
	if row[6] ~= nil and row[6] ~= "" then text = text .. " [" .. row[6] .. "]" end
	if row[3] ~= nil and row[3] ~= "" then text = text .. "  (" .. row[3] .. ")" end
	return text
end

local function showGameList(system, heading, pathFor)
	local page = 1
	while true do
		Script.SetStatus("Loading " .. heading .. "...")
		local res = call(pathFor(page))
		if res == nil then return end

		local labels, ids = {}, {}
		if page > 1 then
			table.insert(labels, "<< Previous page")
			table.insert(ids, "PREV")
		end
		for _, row in ipairs(res.rows) do
			table.insert(labels, gameLabel(row))
			table.insert(ids, row)
		end
		if res.more then
			table.insert(labels, "Next page >>")
			table.insert(ids, "NEXT")
		end

		local title = heading
		if page > 1 or res.more then title = heading .. "  (page " .. page .. ")" end
		checkFinished()
		local pick = popup(title, "No games found", labels)
		if pick == nil then return end

		local choice = ids[pick]
		if choice == "NEXT" then
			page = page + 1
		elseif choice == "PREV" then
			page = page - 1
		else
			openGame(system, choice[1], choice[2])
		end
	end
end

local SECTIONS = { "#", "A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M",
	"N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z" }

local function browse(system)
	while true do
		checkFinished()
		local pick = popup(system.label .. ": pick a letter", "", SECTIONS)
		if pick == nil then return end
		local section = SECTIONS[pick]
		local enc = section
		if section == "#" then enc = "%23" end
		showGameList(system.code, system.label .. ": " .. section, function(page)
			return "/x/list?system=" .. urlEncode(system.code) .. "&section=" .. enc .. "&page=" .. page
		end)
	end
end

local function search(system)
	local kb = Script.ShowKeyboard("Search " .. system.label, "Game name (at least 3 letters)", "", 0)
	if kb == nil or kb.Canceled or trim(kb.Buffer) == "" then return end
	local q = trim(kb.Buffer)
	showGameList(system.code, "Search: " .. q, function(page)
		return "/x/search?system=" .. urlEncode(system.code) .. "&q=" .. urlEncode(q) .. "&page=" .. page
	end)
end

local function downloadsOnPc()
	while true do
		local res = call("/x/jobs")
		if res == nil then return end
		local labels, jobs = {}, {}
		for _, row in ipairs(res.rows) do
			local j = parseJob(row)
			local text = j.title .. " - " .. (stateNames[j.state] or j.state)
			if j.state ~= "ready" and j.state ~= "failed" and j.state ~= "canceled" then
				text = text .. " " .. j.pct .. "%"
			end
			table.insert(labels, text)
			table.insert(jobs, j)
		end
		local pick = popup("Downloads on PC", "Nothing downloaded yet", labels)
		if pick == nil then return end
		local j = jobs[pick]
		offered[j.id] = true

		if j.state == "ready" then
			local r = Script.ShowMessageBox(j.title, j.label .. "\n\n" .. j.msg, "Install to Xbox", "Delete from PC", "Back")
			if r ~= nil and not r.Canceled then
				if r.Button == 1 then installJob(j.id, j.title)
				elseif r.Button == 2 then api("/x/remove?id=" .. j.id) end
			end
		elseif j.state == "failed" or j.state == "canceled" then
			if confirm(j.title, j.label .. "\n\n" .. j.msg, "Remove from list", "Back") then
				api("/x/remove?id=" .. j.id)
			end
		else
			local r = Script.ShowMessageBox(j.title, j.label .. "\n\n" .. j.msg, "Watch progress", "Cancel download", "Back")
			if r ~= nil and not r.Canceled then
				if r.Button == 1 then
					if waitForJob(j.id) then installJob(j.id, j.title) end
				elseif r.Button == 2 then
					api("/x/cancel?id=" .. j.id)
				end
			end
		end
	end
end

-- ---------------------------------------------------------------------------
-- Settings
-- ---------------------------------------------------------------------------

local function askServer()
	local kb = Script.ShowKeyboard("VimmBridge address",
		"The IP and port shown in the VimmBridge window on your PC, e.g. 192.168.1.20:8360",
		cfg.server ~= "" and cfg.server or "192.168.1.", 0)
	if kb == nil or kb.Canceled then return false end
	local s = trim(kb.Buffer)
	s = string.gsub(s, "^https?://", "")
	s = string.gsub(s, "/+$", "")
	if s == "" then return false end
	if not string.find(s, ":", 1, true) then s = s .. ":8360" end
	cfg.server = s
	saveConfig()
	return true
end

local function pickDrive()
	local drives = FileSystem.GetDrives(true)
	if drives == nil then return end
	local labels = {}
	for i, d in ipairs(drives) do
		local text = d.MountPoint
		if d.Name ~= nil and d.Name ~= "" then text = text .. "  (" .. d.Name .. ")" end
		labels[i] = text
	end
	local pick = popup("Install games to", "No storage found", labels)
	if pick == nil then return end
	cfg.drive = string.gsub(drives[pick].MountPoint, "\\+$", "")
	saveConfig()
end

local function settings()
	while true do
		local items = {
			"Server address: " .. (cfg.server ~= "" and cfg.server or "(not set)"),
			"Install to drive: " .. cfg.drive,
			"Delete from PC after install: " .. (cfg.removeAfterInstall == "1" and "Yes" or "No"),
			"Test connection",
		}
		local pick = popup("Settings", "", items)
		if pick == nil then return end
		if pick == 1 then askServer()
		elseif pick == 2 then pickDrive()
		elseif pick == 3 then
			if cfg.removeAfterInstall == "1" then cfg.removeAfterInstall = "0" else cfg.removeAfterInstall = "1" end
			saveConfig()
		elseif pick == 4 then
			local r, err = api("/x/ping")
			if r ~= nil and r.status == "OK" then
				message("Connection", "Connected to VimmBridge at " .. cfg.server .. ".")
			else
				message("Connection", err or "Unexpected reply from the server.")
			end
		end
	end
end

-- ---------------------------------------------------------------------------
-- Main menu
-- ---------------------------------------------------------------------------

local function loadSystems()
	local res = api("/x/systems")
	systems = {}
	if res == nil or res.status ~= "OK" then return false end
	for _, row in ipairs(res.rows) do
		table.insert(systems, { code = row[1], label = row[2] })
	end
	return #systems > 0
end

local function run()
	if cfg.server == "" then
		message("Welcome to Vimm Browser",
			"This script needs the VimmBridge app running on a PC on your network.\n\n" ..
			"Next, enter the address VimmBridge shows when it starts (like 192.168.1.20:8360).")
		if not askServer() then return end
	end

	while not loadSystems() do
		local r = Script.ShowMessageBox("Can't reach VimmBridge",
			"Couldn't connect to " .. cfg.server .. ".\n\nMake sure VimmBridge is running on your PC and both are on the same network.",
			"Try again", "Change address", "Exit")
		if r == nil or r.Canceled or r.Button == 3 then return end
		if r.Button == 2 then askServer() end
	end

	while true do
		local items, actions = {}, {}
		for _, s in ipairs(systems) do
			table.insert(items, "Browse " .. s.label)
			table.insert(actions, function() browse(s) end)
		end
		for _, s in ipairs(systems) do
			table.insert(items, "Search " .. s.label)
			table.insert(actions, function() search(s) end)
		end
		table.insert(items, "Downloads on PC")
		table.insert(actions, downloadsOnPc)
		table.insert(items, "Settings")
		table.insert(actions, settings)

		Script.SetStatus("")
		Script.SetProgress(0)
		checkFinished()
		local pick = popup("Vimm Browser", "", items)
		if pick == nil then break end
		actions[pick]()
	end

	if refreshNeeded then
		refreshGameListOnExit()
	end
end

local function captureError(e)
	local trace = ""
	if debug ~= nil and debug.traceback ~= nil then
		local ok, t = pcall(debug.traceback, tostring(e), 2)
		if ok and type(t) == "string" then trace = t end
	end
	return { msg = tostring(e), trace = trace }
end

function main()
	local ok, err = xpcall(function()
		loadConfig()
		log("Vimm Browser " .. tostring(scriptVersion) .. " started (Lua: " .. tostring(_VERSION) .. ")")
		run()
	end, captureError)
	if not ok then
		log("SCRIPT ERROR: " .. err.msg)
		for line in string.gmatch(err.trace, "[^\n]+") do log("    " .. line) end
		pcall(Script.ShowMessageBox, "Vimm Browser hit a problem",
			err.msg .. "\n\nYour downloads on the PC are safe.\n\n" ..
			"The details are saved on your PC in VimmBridgeData\\vimmbridge.log (inside the VimmBridge folder), " ..
			"and on the Xbox in " .. logPath(),
			"OK")
	end
	if refreshNeeded then
		refreshGameListOnExit()
	end
	log("Vimm Browser closed")
end

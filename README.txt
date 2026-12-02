GROVE COOP FIXES 1.0.0 - fixes for co-op raids with Fika
Made for SPT 4.1.6 + Fika 2.4.6 (on any other version it switches itself off and changes nothing).

INSTALL
 1. Copy the BepInEx and SPT_Runtime folders from the zip into your SPT game folder (the one with EscapeFromTarkov.exe).
 2. Do this on EVERY PC of the group: every player, the PC that hosts the raid, and the headless if you have one.
    The SPT_Runtime part is only used on the PC that runs the SPT server (the other PCs ignore it).
 3. Restart the server, then the game.
 Check: the server console shows "[Grove Coop Fixes] Server part 1.0.0 loaded", and the BepInEx log shows
 "Grove Coop Fixes 1.0.0 active".

WHAT IT FIXES
 Fika co-op: stuck hands / can't loot, network messages lost, split stack desync, revived teammate invisible,
 stuck at "generating weather", slow co-op loading, loading frozen at 90%, crashed player's raid ending at once (headless),
 rejoin: stuck copy on the host, Labyrinth traps, AI ignoring a rejoined player, the REJOIN / LEAVE screen after a crash,
 raid progress lost when the upload is cut at raid end (save rescue).
 Game: memory growing every raid, scope error stopping the next raid, item icon stuck on screen.
 Plus: CANCEL RAID while a raid loads (before START) - everyone back to the menu, nothing lost.

SETTINGS
 F12 > Grove Coop Fixes: position and size of the CANCEL RAID button. Fix switches are under "Advanced settings"
 (only for finding a problem - leave them on).
 Server: SPT_Runtime/user/mods/GroveCoopFixes/config.json (LeavePenalty, CancelRaid, ...).

WORKS WITH
 A headless, a player hosting the raid, solo raids. Raid Recovery (optional) is used to resume raids hosted on a player's PC.
 Without the server part: the REJOIN screen, save rescue and CANCEL RAID stay off, everything else works.

HOW IT CHANGES THE GAME
 Only in memory while the game runs. No file of the game, SPT, Fika or any other mod is changed.
 Uninstall: delete BepInEx/plugins/GroveCoopFixes and SPT_Runtime/user/mods/GroveCoopFixes.

PROBLEMS
 Report them to us, not to the Fika team. Please add BepInEx/LogOutput.log (lines with "Grove Coop Fixes").

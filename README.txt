GROVE COOP FIXES 1.1.0 - fixes for co-op raids with Fika
Tested on SPT 4.1.6 + Fika 2.4.6. On another version it still runs, and a small message at game start says that
version is not tested yet (go back to the tested version or wait for an update if you have problems).

INSTALL
 1. Copy the BepInEx and SPT_Runtime folders from the zip into your SPT game folder (the one with EscapeFromTarkov.exe).
 2. Do this on EVERY PC of the group: every player, the PC that hosts the raid, and the headless if you have one.
    The SPT_Runtime part is only used on the PC that runs the SPT server (the other PCs ignore it).
 3. Restart the server, then the game.
 Check: the server console shows "[Grove Coop Fixes] Server part 1.1.0 loaded", and the BepInEx log shows
 "Grove Coop Fixes 1.1.0 active".
 Updating from an older version: copy the new files over the old ones. This also replaces
 SPT_Runtime/user/mods/GroveCoopFixes/config.json - if you changed it, set your values again.

WHAT IT FIXES
 Fika co-op: stuck hands / can't loot, network messages lost, split stack desync, revived teammate invisible,
 stuck at "generating weather", slow co-op loading, loading frozen at 90%, crashed player's raid ending at once (headless),
 rejoin: stuck copy on the host, Labyrinth traps, AI ignoring a rejoined player, the REJOIN / LEAVE screen after a crash,
 raid progress lost when the upload is cut at raid end (save rescue).
 Game: memory growing every raid, scope error stopping the next raid, item icon stuck on screen.
 Plus: CANCEL RAID while a raid loads (before START) - everyone back to the menu, nothing lost.
 Plus: lost connection to the raid host - a box after 15 s (WAIT / BACK TO MENU, no Alt+F4); BACK TO MENU keeps your
 raid, and the REJOIN screen shows live if the host's raid is running (green = REJOIN now, red = waiting for the host).
 Plus: FORCE REJOIN in the raid's Escape menu (players, not the host): reloads the raid from the host, may fix a desync.
 Plus: ping + packet loss in raid (top left) and a connection card on the raid summary (ping, jitter, loss, graph).
 Plus: "you were killed while you were away" after a REJOIN, and small notices when a fix is off on your PC or a
 teammate's PC (or a teammate has another version).

SETTINGS
 F12 (F1 on a clean SPT install) > Grove Coop Fixes: what each fix is doing on this PC, the CANCEL RAID button (show,
 position, size), the network display (show / hide). Switches for the personal fixes are under "Advanced settings"
 (only for finding a problem - leave them on; turning one off only affects your own game). The group fixes
 (REJOIN / LEAVE, save rescue, CANCEL RAID) have no switch: they must be the same on every PC.
 Server: SPT_Runtime/user/mods/GroveCoopFixes/config.json (LeavePenalty, CancelRaid, ...).

WORKS WITH
 A headless, a player hosting the raid, solo raids. Raid Recovery (optional) is used to resume raids hosted on a player's PC.
 Without the server part: the REJOIN screen, save rescue and CANCEL RAID stay off, everything else works.

HOW IT CHANGES THE GAME
 Only in memory while the game runs. No file of the game, SPT, Fika or any other mod is changed.
 Uninstall: delete BepInEx/plugins/GroveCoopFixes and SPT_Runtime/user/mods/GroveCoopFixes.

PROBLEMS
 Report them to us, not to the Fika team. Please add BepInEx/LogOutput.log (lines with "Grove Coop Fixes").

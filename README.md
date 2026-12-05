# Plugin.MagGameServer

Replacement server for **MAG** (Zipper Interactive, PS3, 2010).
It is a ServerApp plugin that runs next to
[Plugin.Medius](../Plugin.Medius), which serves the SCE-RT/Medius lobby
(MAPS, MAS, MLS). Players queue in that lobby and are handed to this
server for the match.

## Game data and bot maps from your own copy of MAG

No game files are in this repository. The tables the server and bots read
(`Plugin.MagGameServer/Data/`: items, ammo, weapon spread, vehicles,
abilities, levels, spawn points, play-area boundaries and more) and the
bots' map packages are built from your own copy of the game by the
scripts in the **GameDataTools** repository, folder `mag/`:

- `mag/docs/GAME-DATA.md` lists every table, what it is read from and the
  command that builds it.
- `mag/build_maps.py` builds the map package for every level (bots are
  played by [BotBrain](https://github.com/Playforward/BotBrain)). From a
  GameDataTools checkout beside this one and BotBrain's:

```sh
python3 mag/build_maps.py --disc "<disc>/PS3_GAME/USRDIR" --hdd "<rpcs3>/dev_hdd0/game/BCUS98110/USRDIR" --botbrain ../BotBrain --data ../Plugin.MagGameServer/Plugin.MagGameServer/Data --out mag-maps
```

  `--data` is this repository's `Plugin.MagGameServer/Data` (or your own
  rebuild of it); add `--sandbox 180` and level names to build only those
  and play a 3-minute sandbox match on each. `build_maps.py --help` lists
  every level it knows.

### Check the result

Open each `maps/<level>.png`. It shows the walkable ground from above,
lighter where higher:

- The ground should look like the level.
- Both sides' spawns (red and blue) should be inside the walkable area.
- The yellow roam points should sit in the lanes between the sides.
- The cyan camp spots should overlook open ground.

The build log says how many spawn points stand on walkable ground. On the
Sabotage levels, the four attacker parachute drop zones sit in the air, so
16 of 20 is right there. BotBrain's
[docs/ADDING-A-GAME.md](https://github.com/Playforward/BotBrain/blob/main/docs/ADDING-A-GAME.md),
section 4, lists what usually goes wrong. The play-area radius for each
level is in `LEVELS` in GameDataTools' `mag/build_maps.py`; a larger level may need more.

### Use the packages on a server

Copy the `.bbmap` files into the server's map folder. That is
`MapDirectory` in the bot settings, `maps` by default. For a level, the
plugin loads the newest `<level>-*.bbmap` in that folder. The objectives
and vehicles files are only for the sandbox; the server reads its own
tables.

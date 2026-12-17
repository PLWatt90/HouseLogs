# House Logs

A small Windows tray app that keeps a plain text log of everything put into or taken out of the chests in one BitCraft Online player's house.

## Using it

Download `HouseLogs.exe` from the [latest release](https://github.com/PLWatt90/HouseLogs/releases/latest) and put it in a folder of its own: it keeps its files beside itself. Windows 10 or 11, 64-bit, nothing to install. The exe is not signed, so Windows may warn the first time you run it.

The first time, the window opens by itself. Type a player name and press **Check now**: the history is fetched (about half a minute for a house with 20 chests) and the app keeps watching from then on.

After that it sits in the system tray; right-click the house icon (Windows may keep it behind the **^** arrow) for **Open** and **Exit** (double-click also opens). Closing the window leaves it running. Starting the exe again opens the window of the copy already running.

In the window, set whose house to watch, how many days to keep, and how often to check, then press **Save** or **Check now**. The search boxes filter by player, item and chest name, the **Action** list shows only withdrawals or only deposits, and all of them can be combined.

Files are in `Data` beside the exe (or `Documents\House Logs` if the exe is somewhere read-only):

- `<player>.log`: the log, oldest first, one line per entry: `time | player | action | quantity | item | chest | entry id`. Times are local with the UTC offset.
- `<player>.state.json`: which chests are known and how far each has been read.
- `settings.json`: player, days to keep, minutes between checks.

The log holds other players' names and activity, so think before sharing it.

House Logs is a fan-made tool, not connected to Clockwork Labs or Bitjita. It only reads data and does nothing in the game.

## Where the data comes from

Bitjita's public API, read-only, without a login (<https://bitjita.com/docs/api>):

- `/api/players?q=` finds the player's id.
- `/api/players/{id}/housing` and `/housing/{house}` list the chests in the house, with nicknames.
- `/api/logs/storage?buildingEntityId=` gives each chest's entries by every player. It returns newest first, at most 1000 per page. `afterId` pages to older entries, despite its name. An unreadable `since` gives a 500.

A check is two requests plus one per chest, at least 300 ms apart (the API allows 250 a minute). Each check re-reads the last two hours, and once a day the whole period, in case Bitjita received something late. The game numbers entries separately in each region, so `region-id` identifies an entry.

The game itself deletes storage logs after 14 days (`storage_log_cleanup_agent.rs`); Bitjita keeps them longer.

### Chests that were removed from the house

Bitjita keeps the entries of a chest that no longer exists, but not its name or where it stood. The app counts such a chest as part of the house only if one player used it within 5 seconds of using a known house chest (directly or through another chest linked that way). The game needs the player in reach of both, and a house interior is closed off from outside. They are listed as `Removed chest ######`. On the test house every limit from 3 to 15 seconds gave the same 22 chests, and the nearest use of a chest known to be outside was 21.7 seconds away.

Chests from a house the player has since moved out of cannot be recognised this way and are left out. Chests that are removed while the app knows them keep their names.

## Building

```
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o <out>
```

Leave `EnableCompressionInSingleFile` off: it halves the file but the idle app then uses about four times the private memory.

## Checks

Results go to a file because a windowed exe has no console. Each must end in `ALL PASS`.

- `--selfcheck <txt>`: history, duplicates, restarts, retention, failures and search, against a made-up server. No network.
- `--uicheck <txt> <png>`: the real tray menu and window against the made-up server, plus a picture.
- `--once <txt>`: one live check using the settings in the data folder.
- `--data <folder>` with any of these, or on its own, uses another data folder.

## License

[MIT](LICENSE)

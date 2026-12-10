# Implementation status

Protocol version 1 declares `events.player-positions` with a three-second minimum interval. Each batch contains all included clients in game (human clients by default; bots when enabled), with their current server entity origin and map dimension, including dead players and spectators. A missing entity defers the complete batch. Chat events include the current position.

Only one position batch may await receipt. The next fresh capture waits three seconds after the exact matching receipt; unrelated, duplicate and future receipts do not release the gate. A missing receipt closes the connection after thirty seconds. Re-identification creates a new transient position stream and discards old snapshots. Gameplay event replay remains independent. Legacy protocol connections do not push positions.

The pinned release build and static contracts pass, and the SourcePawn receipt timing test compiles with it. Real Windows Steam client acceptance on Linux server build 27272151 with Windows client build 27272176 covers moving positions, quiet sync without location polling, a typed waypoint command right after moving, and fresh positions after a connector reconnect and after a dropped connection. The position sampler costs a median of 74 microseconds of game-thread time per second with seven players. This does not requalify every catalog target.

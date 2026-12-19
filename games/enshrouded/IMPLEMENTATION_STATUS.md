# Enshrouded connector implementation status

## Pushed player positions

The plugin declares `events.player-positions` on protocol v1 with a three-second interval. Each batch is one read on the
game thread for all online players, requested by an action worker. A player who has no spawned entity yet is left out until
they have one and never holds back the others.

One batch may be awaiting its acknowledgement at a time; the next read starts three seconds after it. A missing
acknowledgement reconnects after thirty seconds. A read that takes longer than five seconds is discarded without touching the
connection, and `/health` counts it under `diagnostics.native.positions.readTimeouts`. Batches use a connection-scoped
stream and never enter the saved event outbox, so a reconnect does not replay old positions.

Chat events carry no `position`: the chat hook gives the sender's name but no safe read of their transform at that moment.
Commands read the current position through `players.location`.

`mod/tests/native/bridge_test.cpp` covers the capability, the payload, acknowledgement pacing, a player without a position, a
slow or queued read, and a fresh stream after a reconnect.

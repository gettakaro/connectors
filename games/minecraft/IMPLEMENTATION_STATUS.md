# Minecraft connector implementation status

## Pushed player positions

Issue [#932](https://github.com/gettakaro/connectors/issues/932) is implemented in the
Paper, NeoForge and Fabric source. Each loader checks twice a second from its server tick
and reads all online players' positions there; nothing else runs on the server thread. A
sender thread builds the `player-positions` batch and sends it. The shared core declares
`events.player-positions` with `intervalSeconds: 3` on protocol v1. Each batch holds the
player UUID and current position. The same current position is attached to player chat
events, so chat commands such as `settp` save the spot the player stands on. Paper's
asynchronous chat callback marshals its location read to the server thread.

The protocol limit is 1000 players per batch. If more than 1000 are online, the
connector warns and skips the snapshot rather than sending a rejected payload.
Position snapshots are not generated while disconnected; a reconnect starts a new stream
with a fresh sample. One snapshot can be in flight; the next capture waits three seconds
after its matching receipt ACK. A missing receipt for 30 seconds reconnects the socket.
Captures from the previous connection or older than the interval are dropped, a snapshot
queued before a reconnect never leaves on the new stream, and a snapshot that could not be
sent gives its sequence number back so the stream has no gap. Protocol v0 keeps its
existing polled location behavior.

**Verification:** Core protocol tests cover the capability parameters, the v1 payload,
receipt-based pacing, missing-ACK reconnects, stale captures, off-thread sending, the
returned sequence number and the chat position. Core tests and builds of all maintained
targets pass in a JDK 25 container. Fabric 26.3 was verified with a real client: positions
followed a walking player, Takaro stopped polling locations, a chat command saved the
current spot right after the player moved, and pushes resumed with a fresh position after
a Takaro outage. Paper, NeoForge and the other Fabric versions share this code and are
build-tested.

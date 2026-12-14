# Rust connector implementation status

The connector offers Generic Game Protocol v1 with v0 fallback. Its v1 manifest declares
`events.player-positions` with `intervalSeconds: 3`. While identified on v1, the game thread
reads online players' positions and a thread-pool task builds and pushes the batch, after the previous receipt
acknowledgement plus three seconds; a chat event carries its sender's current position. Position batches use a replaceable connection-scoped stream, separate
from durable gameplay events. No position batch is queued while disconnected or replayed after reconnect.
Only one position batch waits for acknowledgement at a time, so a slow socket cannot compress
multiple batches into a burst. Missing position acknowledgements force reconnect after 30 seconds.
The connection watchdog can retire a socket operation even when Mono leaves it pending after
cancellation or Abort, so a connection attempt made during an outage cannot prevent later retries.

The protocol harness checks the manifest, event shape, distinct player IDs, 1000-entry limit,
receipt pacing, and socket operations that ignore cancellation. On Rust `27241826` with Carbon 2.0.268 and a
real Windows client, player movement updated Takaro within one batch without background location polling, a chat
`@settp` right after walking stored the spot the player stood on, and after a connector reload and after a dropped
connection a new position stream resumed with coordinates sampled after movement during the gap. Reading 200 players' positions
takes about 0.1 ms of game-thread time per batch; building and serializing it (10 to 17 ms for 200 players) runs off
the game thread. This does not requalify every catalog target.

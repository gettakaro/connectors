# Position push status

Issue [gettakaro/connectors#932](https://github.com/gettakaro/connectors/issues/932)

- Protocol v1 declares `events.player-positions` with `intervalSeconds: 3`.
- The dedicated server captures all online players' current peer or public positions on the Unity thread. It publishes a batch only when every player has a real observation, only after the previous batch is acknowledged and at least three seconds have elapsed. Missing observations postpone a batch; cached locations are not substituted. Position batches use a connection-scoped stream and are discarded on disconnect rather than entering the replay queue.
- A matching position acknowledgement starts the minimum interval; one batch is in flight at a time, so stalled writes cannot compress receipt times. A missing acknowledgement reconnects after 30 seconds.
- A peer-bound `chat-message` includes the sender's current server-observed peer position when available.
- Reference-free protocol tests and a real-assembly plugin build cover the wire shape and compilation. Live-verified on Valheim 1.0.32 with a real game client through Takaro staging: movement updates stored positions, chat commands save the current position, the quiet online connection has no background location polling or rate errors, and an outage recovers with a fresh position stream.
- The Unity-thread snapshot reads only the player list and each owning peer's reference position. Measured with one player on a 1.0.32 server: about 60 microseconds per snapshot, roughly 25 snapshots a minute, and no measurable change in frame time with the push on or off.
- Batches leave about every 4 to 5 seconds, because the 3-second interval starts when Takaro acknowledges the previous batch. Commands still read the exact spot, because the chat message carries the sender's position.

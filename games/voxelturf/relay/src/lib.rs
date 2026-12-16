//! The Takaro relay for Voxel Turf: holds the Takaro connection and talks to the game's Lua mod over the game's
//! external API (UDP). The game's Lua has no sockets, so this small program runs next to the server.
pub mod actions;
pub mod app;
pub mod args;
pub mod bans;
pub mod client;
pub mod config;
pub mod link;
pub mod log;
pub mod logtail;
pub mod map;
pub mod players;
pub mod profile;
pub mod time;

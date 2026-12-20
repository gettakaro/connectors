//! The part of the Counter-Strike 1.6 module that talks to Takaro. It is linked into the Metamod plugin in ../module,
//! which is the only part that touches the game; ffi.rs is the border between the two.
pub mod actions;
pub mod app;
pub mod args;
pub mod bans;
pub mod catalog;
pub mod client;
pub mod config;
pub mod deliveries;
pub mod game;
pub mod log;
pub mod map;
pub mod places;
pub mod players;
pub mod profile;
pub mod time;

mod ffi;

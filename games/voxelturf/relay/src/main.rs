//! takaro-voxelturf: start it next to the Voxel Turf server. It reads TakaroConfig.txt from its own folder
//! (or the path after --config) and keeps its state in takaro-data/ there.
use std::net::{SocketAddr, ToSocketAddrs};
use std::path::PathBuf;
use std::sync::Arc;
use takaro::{app::App, config, link::Link, log::Log, profile::VERSION};

const EXAMPLE: &str = include_str!("../../TakaroConfig.txt.example");

fn main() {
    let args: Vec<String> = std::env::args().collect();
    if args.iter().any(|a| a == "--version" || a == "-V") {
        println!("takaro-voxelturf {VERSION}");
        return;
    }
    let path = args
        .iter()
        .position(|a| a == "--config")
        .and_then(|i| args.get(i + 1))
        .map(PathBuf::from)
        .unwrap_or_else(|| std::env::current_exe().ok().and_then(|e| e.parent().map(|d| d.join(config::FILE_NAME))).unwrap_or_else(|| config::FILE_NAME.into()));
    let base = path.parent().map(|p| if p.as_os_str().is_empty() { PathBuf::from(".") } else { p.to_path_buf() }).unwrap_or_else(|| ".".into());
    let text = match std::fs::read_to_string(&path) {
        Ok(t) => t,
        Err(_) => {
            let _ = std::fs::write(&path, EXAMPLE);
            eprintln!("No {} yet: wrote an example there. Fill in the tokens and GAME_DIR/GAME_PORT, then start again.", path.display());
            std::process::exit(2);
        }
    };
    let cfg = config::Config::parse(&text, &base);
    let data = base.join("takaro-data");
    let log = Arc::new(Log::new(Some(data.join("logs").join("takaro.log")), cfg.debug));
    log.info(&format!("takaro-voxelturf {VERSION} starting, server folder {}", cfg.game_dir.display()));

    let secret = match config::ensure_secret(&cfg.game_dir) {
        Ok((s, fresh)) => {
            if fresh {
                log.warn("wrote a new secret into mods/takaro/scripts/takaro_settings.lua: restart the Voxel Turf server once so it reads it");
            }
            s
        }
        Err(e) => {
            log.error(&e);
            eprintln!("{e}");
            std::process::exit(2);
        }
    };
    let game: SocketAddr = match (cfg.game_host.as_str(), cfg.game_port).to_socket_addrs().ok().and_then(|mut a| a.find(SocketAddr::is_ipv4)) {
        Some(a) => a,
        None => {
            log.error(&format!("GAME_HOST '{}' is not an IPv4 address or name", cfg.game_host));
            std::process::exit(2);
        }
    };
    let bind: SocketAddr = if game.ip().is_loopback() { ([127, 0, 0, 1], cfg.relay_port).into() } else { ([0, 0, 0, 0], cfg.relay_port).into() };
    let link = match Link::new(bind, game, secret, log.clone()) {
        Ok(l) => l,
        Err(e) => {
            log.error(&format!("cannot use UDP port {} (RELAY_PORT): {e}. Is another relay running?", cfg.relay_port));
            std::process::exit(2);
        }
    };
    let app = App::new(cfg, Some(data), link.clone(), log.clone());
    let handler = app.clone();
    if let Err(e) = link.start(Box::new(move |cmd, payload| handler.from_game(cmd, payload))) {
        log.error(&format!("cannot start the game link: {e}"));
        std::process::exit(1);
    }
    app.start();
    loop {
        std::thread::park();
    }
}

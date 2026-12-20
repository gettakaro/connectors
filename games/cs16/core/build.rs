fn main() {
    println!("cargo:rerun-if-env-changed=TAKARO_VERSION");
    println!("cargo:rerun-if-changed=../version.txt");
    let version = std::env::var("TAKARO_VERSION").ok().filter(|v| !v.is_empty()).unwrap_or_else(|| {
        std::fs::read_to_string("../version.txt").map(|s| s.trim().to_string()).unwrap_or_else(|_| "0.0.0".into())
    });
    println!("cargo:rustc-env=TAKARO_VERSION={version}");
}

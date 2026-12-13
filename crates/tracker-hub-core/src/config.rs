use anyhow::Context;
use serde::Deserialize;
use std::env;
use std::path::{Path, PathBuf};

/// Runtime configuration for the daemon.
#[derive(Debug, Clone)]
pub struct Config {
    pub runtime_dir: PathBuf,
    pub consumer_socket: PathBuf,
    pub backend_socket: PathBuf,
    pub state_path: PathBuf,
    pub calibrations_path: PathBuf,
    pub log_level: String,
}

#[derive(Debug, Default, Deserialize)]
struct FileConfig {
    #[serde(default)]
    hub: HubSection,
}

#[derive(Debug, Default, Deserialize)]
struct HubSection {
    runtime_dir: Option<PathBuf>,
    consumer_socket: Option<PathBuf>,
    backend_socket: Option<PathBuf>,
    state_path: Option<PathBuf>,
    calibrations_path: Option<PathBuf>,
    log_level: Option<String>,
}

impl Config {
    pub fn load(
        config_path: Option<&Path>,
        runtime_dir_override: Option<PathBuf>,
        log_level_override: Option<String>,
    ) -> anyhow::Result<Self> {
        let file = match config_path {
            Some(path) => {
                let text = std::fs::read_to_string(path)
                    .with_context(|| format!("reading config {}", path.display()))?;
                toml::from_str::<FileConfig>(&text)
                    .with_context(|| format!("parsing config {}", path.display()))?
            }
            None => FileConfig::default(),
        };

        let runtime_dir = runtime_dir_override
            .or_else(|| env::var_os("TRACKER_HUB_RUNTIME_DIR").map(PathBuf::from))
            .or(file.hub.runtime_dir)
            .unwrap_or_else(default_runtime_dir);

        let consumer_socket = file
            .hub
            .consumer_socket
            .map(|p| absolute_in(&runtime_dir, p))
            .unwrap_or_else(|| runtime_dir.join("consumer.sock"));

        let backend_socket = file
            .hub
            .backend_socket
            .map(|p| absolute_in(&runtime_dir, p))
            .unwrap_or_else(|| runtime_dir.join("backend.sock"));

        let state_path = file
            .hub
            .state_path
            .unwrap_or_else(|| default_state_dir().join("state.json"));

        let calibrations_path = file
            .hub
            .calibrations_path
            .unwrap_or_else(|| default_config_dir().join("calibrations.json"));

        let log_level = log_level_override
            .or_else(|| env::var("TRACKER_HUB_LOG").ok())
            .or(file.hub.log_level)
            .unwrap_or_else(|| "info".to_string());

        Ok(Self {
            runtime_dir,
            consumer_socket,
            backend_socket,
            state_path,
            calibrations_path,
            log_level,
        })
    }
}

fn absolute_in(base: &Path, path: PathBuf) -> PathBuf {
    if path.is_absolute() {
        path
    } else {
        base.join(path)
    }
}

fn default_runtime_dir() -> PathBuf {
    if let Some(dir) = env::var_os("XDG_RUNTIME_DIR") {
        return PathBuf::from(dir).join("tracker-hub");
    }

    // Development fallback when there is no graphical session.
    let uid = unsafe { libc::getuid() };
    env::temp_dir().join(format!("tracker-hub-{uid}"))
}

fn default_state_dir() -> PathBuf {
    if let Some(dir) = env::var_os("XDG_STATE_HOME") {
        return PathBuf::from(dir).join("tracker-hub");
    }
    if let Some(home) = env::var_os("HOME") {
        return PathBuf::from(home)
            .join(".local")
            .join("state")
            .join("tracker-hub");
    }
    default_runtime_dir().join("state")
}

fn default_config_dir() -> PathBuf {
    if let Some(dir) = env::var_os("XDG_CONFIG_HOME") {
        return PathBuf::from(dir).join("tracker-hub");
    }
    if let Some(home) = env::var_os("HOME") {
        return PathBuf::from(home).join(".config").join("tracker-hub");
    }
    default_runtime_dir().join("config")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn example_config_parses() {
        let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("../../config.example.toml");
        let config = Config::load(Some(&path), None, None).unwrap();
        assert_eq!(config.log_level, "info");
        assert!(config.consumer_socket.ends_with("consumer.sock"));
        assert!(config.backend_socket.ends_with("backend.sock"));
    }
}

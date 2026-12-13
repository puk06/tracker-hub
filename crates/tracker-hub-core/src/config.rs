use anyhow::Context;
use serde::Deserialize;
use std::collections::HashMap;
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
    pub backends: Vec<BackendConfig>,
}

/// A backend process that the core starts and supervises.
#[derive(Debug, Clone)]
pub struct BackendConfig {
    pub name: String,
    pub exec: PathBuf,
    pub args: Vec<String>,
    pub restart: bool,
}

#[derive(Debug, Default, Deserialize)]
struct FileConfig {
    #[serde(default)]
    hub: HubSection,
    #[serde(default)]
    backends: HashMap<String, BackendSection>,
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

#[derive(Debug, Default, Deserialize)]
struct BackendSection {
    enabled: Option<bool>,
    exec: Option<PathBuf>,
    args: Option<Vec<String>>,
    restart: Option<bool>,
}

impl Config {
    pub fn load(
        config_path: Option<&Path>,
        runtime_dir_override: Option<PathBuf>,
        log_level_override: Option<String>,
    ) -> anyhow::Result<Self> {
        let config_path = match config_path {
            Some(path) => Some(path.to_path_buf()),
            None => default_config_file(),
        };

        let file = match &config_path {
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

        let config_base = config_path
            .as_deref()
            .and_then(|path| path.parent())
            .unwrap_or_else(|| Path::new("."));

        let mut backends = Vec::new();
        for (name, section) in file.backends {
            if !section.enabled.unwrap_or(false) {
                continue;
            }

            let exec = section
                .exec
                .with_context(|| format!("backend '{name}' is enabled but has no exec"))?;

            backends.push(BackendConfig {
                name,
                exec: resolve_exec(config_base, exec),
                args: section.args.unwrap_or_default(),
                restart: section.restart.unwrap_or(true),
            });
        }
        backends.sort_by(|a, b| a.name.cmp(&b.name));

        Ok(Self {
            runtime_dir,
            consumer_socket,
            backend_socket,
            state_path,
            calibrations_path,
            log_level,
            backends,
        })
    }
}

fn resolve_exec(base: &Path, exec: PathBuf) -> PathBuf {
    if exec.is_absolute() {
        return exec;
    }

    if exec.to_string_lossy().contains('/') {
        base.join(exec)
    } else {
        // A bare command name is resolved through PATH by Command.
        exec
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

fn default_config_file() -> Option<PathBuf> {
    let config_home = if let Some(dir) = env::var_os("XDG_CONFIG_HOME") {
        PathBuf::from(dir)
    } else {
        let home = env::var_os("HOME")?;
        PathBuf::from(home).join(".config")
    };

    let path = config_home.join("tracker-hub").join("config.toml");
    path.is_file().then_some(path)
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

    #[test]
    fn backend_config_parses() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("config.toml");

        std::fs::write(
            &path,
            r#"
[hub]
log_level = "debug"

[backends.fake]
enabled = true
exec = "fake-backend"
args = ["--trackers", "2"]
restart = false

[backends.disabled]
enabled = false
exec = "not-started"
"#,
        )
        .unwrap();

        let config = Config::load(Some(&path), Some(dir.path().to_path_buf()), None).unwrap();

        assert_eq!(config.backends.len(), 1);
        let backend = &config.backends[0];
        assert_eq!(backend.name, "fake");
        assert_eq!(backend.exec, PathBuf::from("fake-backend"));
        assert_eq!(backend.args, ["--trackers", "2"]);
        assert!(!backend.restart);
    }

    #[test]
    fn backend_relative_exec_is_resolved_against_config_dir() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("config.toml");

        std::fs::write(
            &path,
            r#"
[backends.vut]
enabled = true
exec = "./bin/tracker-hub-vut"
"#,
        )
        .unwrap();

        let config = Config::load(Some(&path), Some(dir.path().to_path_buf()), None).unwrap();

        assert_eq!(
            config.backends[0].exec,
            dir.path().join("./bin/tracker-hub-vut")
        );
    }
}

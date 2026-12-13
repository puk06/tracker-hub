use crate::config::BackendConfig;
use std::path::PathBuf;
use std::process::Stdio;
use std::time::{Duration, Instant};
use tokio::process::{Child, Command};
use tokio::sync::watch;
use tracing::{info, warn};

/// Starts a backend process and restarts it with exponential backoff.
pub struct BackendSupervisor {
    config: BackendConfig,
    backend_socket: PathBuf,
}

impl BackendSupervisor {
    pub fn new(config: BackendConfig, backend_socket: PathBuf) -> Self {
        Self {
            config,
            backend_socket,
        }
    }

    pub async fn run(self, mut shutdown: watch::Receiver<bool>) {
        let mut backoff = Duration::from_secs(1);

        loop {
            if *shutdown.borrow() {
                break;
            }

            info!(
                backend = %self.config.name,
                exec = %self.config.exec.display(),
                "starting backend"
            );

            let mut command = Command::new(&self.config.exec);
            command
                .args(&self.config.args)
                .env("TRACKER_HUB_BACKEND_SOCKET", &self.backend_socket)
                .env("TRACKER_HUB_BACKEND_NAME", &self.config.name)
                .stdin(Stdio::null())
                .stdout(Stdio::inherit())
                .stderr(Stdio::inherit())
                .kill_on_drop(true);

            let started = Instant::now();
            match command.spawn() {
                Ok(mut child) => {
                    tokio::select! {
                        status = child.wait() => match status {
                            Ok(status) => {
                                warn!(backend = %self.config.name, %status, "backend exited");
                            }
                            Err(e) => {
                                warn!(backend = %self.config.name, "backend wait failed: {e}");
                            }
                        },
                        _ = shutdown.changed() => {
                            if *shutdown.borrow() {
                                info!(backend = %self.config.name, "stopping backend");
                                terminate(&mut child).await;
                                break;
                            }
                        }
                    }
                }
                Err(e) => {
                    warn!(
                        backend = %self.config.name,
                        exec = %self.config.exec.display(),
                        "could not start backend: {e}"
                    );
                }
            }

            if !self.config.restart {
                break;
            }

            if started.elapsed() >= Duration::from_secs(30) {
                backoff = Duration::from_secs(1);
            }

            info!(
                backend = %self.config.name,
                delay_ms = backoff.as_millis(),
                "restarting backend"
            );

            tokio::select! {
                _ = tokio::time::sleep(backoff) => {}
                _ = shutdown.changed() => {
                    if *shutdown.borrow() {
                        break;
                    }
                }
            }

            backoff = (backoff * 2).min(Duration::from_secs(30));
        }

        info!(backend = %self.config.name, "backend supervisor stopped");
    }
}

async fn terminate(child: &mut Child) {
    #[cfg(unix)]
    if let Some(id) = child.id() {
        // Ask nicely first so the backend can stop the vendor tracker server.
        unsafe {
            libc::kill(id as i32, libc::SIGTERM);
        }
    }

    match tokio::time::timeout(Duration::from_secs(5), child.wait()).await {
        Ok(_) => {}
        Err(_) => {
            warn!("backend did not stop after SIGTERM; killing it");
            let _ = child.start_kill();
            let _ = child.wait().await;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn stops_child_on_shutdown() {
        let config = BackendConfig {
            name: "test".to_string(),
            exec: PathBuf::from("/bin/sleep"),
            args: vec!["30".to_string()],
            restart: false,
        };

        let (sender, receiver) = watch::channel(false);
        let task = tokio::spawn(async move {
            BackendSupervisor::new(config, PathBuf::from("/tmp/tracker-hub-test.sock"))
                .run(receiver)
                .await;
        });

        tokio::time::sleep(Duration::from_millis(100)).await;
        sender.send(true).unwrap();

        let result = tokio::time::timeout(Duration::from_secs(10), task).await;
        assert!(result.is_ok(), "supervisor did not stop");
    }
}

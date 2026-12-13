use anyhow::Context;
use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::path::PathBuf;
use tokio::sync::RwLock;

fn default_true() -> bool {
    true
}

fn default_role() -> String {
    "none".to_string()
}

#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct TrackerPrefs {
    #[serde(default = "default_true")]
    pub enabled: bool,
    #[serde(default = "default_role")]
    pub role: String,
}

impl Default for TrackerPrefs {
    fn default() -> Self {
        Self {
            enabled: true,
            role: default_role(),
        }
    }
}

#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct StateData {
    #[serde(default)]
    pub trackers: HashMap<String, TrackerPrefs>,
}

/// Persisted per-tracker preferences (enabled and role).
pub struct StateStore {
    path: PathBuf,
    data: RwLock<StateData>,
}

impl StateStore {
    pub async fn load(path: PathBuf) -> anyhow::Result<Self> {
        let data = match tokio::fs::read_to_string(&path).await {
            Ok(text) => serde_json::from_str(&text)
                .with_context(|| format!("parsing state {}", path.display()))?,
            Err(e) if e.kind() == std::io::ErrorKind::NotFound => StateData::default(),
            Err(e) => return Err(e).with_context(|| format!("reading state {}", path.display())),
        };

        Ok(Self {
            path,
            data: RwLock::new(data),
        })
    }

    pub async fn prefs(&self, id: &str) -> TrackerPrefs {
        self.data
            .read()
            .await
            .trackers
            .get(id)
            .cloned()
            .unwrap_or_default()
    }

    pub async fn set_enabled(&self, id: &str, enabled: bool) -> anyhow::Result<()> {
        {
            let mut data = self.data.write().await;
            data.trackers.entry(id.to_string()).or_default().enabled = enabled;
        }
        self.save().await
    }

    pub async fn set_role(&self, id: &str, role: &str) -> anyhow::Result<()> {
        {
            let mut data = self.data.write().await;
            data.trackers.entry(id.to_string()).or_default().role = role.to_string();
        }
        self.save().await
    }

    async fn save(&self) -> anyhow::Result<()> {
        let data = self.data.read().await.clone();
        let json = serde_json::to_vec_pretty(&data).context("serialising state")?;

        if let Some(parent) = self.path.parent() {
            tokio::fs::create_dir_all(parent)
                .await
                .with_context(|| format!("creating state directory {}", parent.display()))?;
        }

        let tmp = self.path.with_extension("json.tmp");
        tokio::fs::write(&tmp, json)
            .await
            .with_context(|| format!("writing {}", tmp.display()))?;
        tokio::fs::rename(&tmp, &self.path)
            .await
            .with_context(|| format!("replacing {}", self.path.display()))?;
        Ok(())
    }
}

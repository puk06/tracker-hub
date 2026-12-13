use crate::state::TrackerPrefs;
use std::collections::HashMap;
use tokio::sync::RwLock;
use tracker_hub_protocol::{SourceInfo, TrackerAdded, TrackerInfo};

#[derive(Debug, Clone)]
pub struct Source {
    pub id: String,
    pub kind: String,
    pub display_name: String,
    pub space_fingerprint: Option<String>,
    pub capabilities: Vec<String>,
}

#[derive(Debug, Clone)]
pub struct Tracker {
    pub index: u16,
    pub id: String,
    pub source: String,
    pub backend_tracker_id: u32,
    pub name: String,
    pub serial: String,
    pub model: String,
    pub role: String,
    pub connected: bool,
    pub enabled: bool,
    pub battery: Option<u8>,
    pub capabilities: Vec<String>,
    pub group: String,
    pub last_update_ns: i64,
}

impl Tracker {
    pub fn to_info(&self) -> TrackerInfo {
        TrackerInfo {
            index: self.index,
            id: self.id.clone(),
            source: self.source.clone(),
            name: self.name.clone(),
            serial: self.serial.clone(),
            model: self.model.clone(),
            role: self.role.clone(),
            connected: self.connected,
            enabled: self.enabled,
            battery: self.battery,
            capabilities: self.capabilities.clone(),
            group: self.group.clone(),
        }
    }
}

#[derive(Debug, Default)]
struct Inner {
    sources: HashMap<String, Source>,
    trackers: HashMap<String, Tracker>,
    /// `backend_tracker_id` is unique within one backend process.
    by_backend_id: HashMap<u32, String>,
    by_index: HashMap<u16, String>,
    next_index: u16,
}

/// The in-memory tracker registry.
#[derive(Debug, Default)]
pub struct Registry {
    inner: RwLock<Inner>,
}

impl Registry {
    pub async fn register_source(&self, source: SourceInfo) {
        let source = Source {
            id: source.id,
            kind: source.kind,
            display_name: source.display_name,
            space_fingerprint: source.space_fingerprint,
            capabilities: source.capabilities,
        };
        self.inner
            .write()
            .await
            .sources
            .insert(source.id.clone(), source);
    }

    pub fn global_id(source: &str, serial: Option<&str>, backend_tracker_id: u32) -> String {
        match serial {
            Some(serial) if !serial.is_empty() => format!("{source}/{serial}"),
            _ => format!("{source}/id-{backend_tracker_id}"),
        }
    }

    pub async fn add_tracker(&self, added: &TrackerAdded, prefs: TrackerPrefs) -> TrackerInfo {
        let mut inner = self.inner.write().await;
        let id = Self::global_id(
            &added.source,
            added.serial.as_deref(),
            added.backend_tracker_id,
        );

        let index = match inner.trackers.get(&id) {
            Some(existing) => existing.index,
            None => allocate_index(&mut inner),
        };

        // If a tracker reconnects with a different SDK id, move the mapping.
        inner.by_backend_id.retain(|_, value| value != &id);
        inner
            .by_backend_id
            .insert(added.backend_tracker_id, id.clone());
        inner.by_index.insert(index, id.clone());

        let tracker = Tracker {
            index,
            id: id.clone(),
            source: added.source.clone(),
            backend_tracker_id: added.backend_tracker_id,
            name: added.name.clone(),
            serial: added.serial.clone().unwrap_or_default(),
            model: added.model.clone().unwrap_or_default(),
            role: prefs.role,
            connected: true,
            enabled: prefs.enabled,
            battery: added.battery,
            capabilities: added.capabilities.clone(),
            group: added.source.clone(),
            last_update_ns: 0,
        };

        let info = tracker.to_info();
        inner.trackers.insert(id, tracker);
        info
    }

    pub async fn update_state(
        &self,
        backend_tracker_id: u32,
        connected: bool,
        battery: Option<u8>,
    ) -> Option<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let id = inner.by_backend_id.get(&backend_tracker_id)?.clone();
        let tracker = inner.trackers.get_mut(&id)?;
        tracker.connected = connected;
        if let Some(battery) = battery {
            tracker.battery = Some(battery);
        }
        Some(tracker.to_info())
    }

    pub async fn touch_pose(&self, backend_tracker_id: u32, time_ns: i64) {
        let mut inner = self.inner.write().await;
        let Some(id) = inner.by_backend_id.get(&backend_tracker_id).cloned() else {
            return;
        };
        if let Some(tracker) = inner.trackers.get_mut(&id) {
            tracker.last_update_ns = time_ns;
        }
    }

    /// Marks a tracker connected if a pose arrives after a stale timeout.
    /// Returns the updated info only when the state changed.
    pub async fn mark_connected(&self, backend_tracker_id: u32) -> Option<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let id = inner.by_backend_id.get(&backend_tracker_id)?.clone();
        let tracker = inner.trackers.get_mut(&id)?;
        if tracker.connected {
            return None;
        }
        tracker.connected = true;
        Some(tracker.to_info())
    }

    pub async fn stale_trackers(&self, now_ns: i64, timeout_ns: i64) -> Vec<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let mut changed = Vec::new();

        for tracker in inner.trackers.values_mut() {
            if !tracker.connected || tracker.last_update_ns == 0 {
                continue;
            }
            if now_ns.saturating_sub(tracker.last_update_ns) > timeout_ns {
                tracker.connected = false;
                changed.push(tracker.to_info());
            }
        }

        changed
    }

    pub async fn mark_backend_tracker_disconnected(
        &self,
        backend_tracker_id: u32,
    ) -> Option<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let id = inner.by_backend_id.get(&backend_tracker_id)?.clone();
        let tracker = inner.trackers.get_mut(&id)?;
        tracker.connected = false;
        Some(tracker.to_info())
    }

    pub async fn mark_source_disconnected(&self, source: &str) -> Vec<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let mut changed = Vec::new();
        for tracker in inner.trackers.values_mut() {
            if tracker.source == source && tracker.connected {
                tracker.connected = false;
                changed.push(tracker.to_info());
            }
        }
        changed
    }

    pub async fn set_enabled(&self, id: &str, enabled: bool) -> Option<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let tracker = inner.trackers.get_mut(id)?;
        tracker.enabled = enabled;
        Some(tracker.to_info())
    }

    pub async fn set_role(&self, id: &str, role: &str) -> Option<TrackerInfo> {
        let mut inner = self.inner.write().await;
        let tracker = inner.trackers.get_mut(id)?;
        tracker.role = role.to_string();
        Some(tracker.to_info())
    }

    pub async fn get(&self, id: &str) -> Option<Tracker> {
        self.inner.read().await.trackers.get(id).cloned()
    }

    pub async fn list(&self) -> Vec<TrackerInfo> {
        let mut trackers: Vec<_> = self
            .inner
            .read()
            .await
            .trackers
            .values()
            .map(Tracker::to_info)
            .collect();
        trackers.sort_by_key(|tracker| tracker.index);
        trackers
    }

    pub async fn index_for_backend_id(&self, backend_tracker_id: u32) -> Option<u16> {
        let inner = self.inner.read().await;
        let id = inner.by_backend_id.get(&backend_tracker_id)?;
        inner.trackers.get(id).map(|tracker| tracker.index)
    }

    pub async fn is_enabled_index(&self, index: u16) -> bool {
        let inner = self.inner.read().await;
        inner
            .by_index
            .get(&index)
            .and_then(|id| inner.trackers.get(id))
            .map(|tracker| tracker.enabled)
            .unwrap_or(false)
    }

    pub async fn group_for_index(&self, index: u16) -> Option<String> {
        let inner = self.inner.read().await;
        inner
            .by_index
            .get(&index)
            .and_then(|id| inner.trackers.get(id))
            .map(|tracker| tracker.group.clone())
    }

    pub async fn tracker_id_for_index(&self, index: u16) -> Option<String> {
        self.inner.read().await.by_index.get(&index).cloned()
    }
}

fn allocate_index(inner: &mut Inner) -> u16 {
    loop {
        let index = inner.next_index;
        inner.next_index = inner.next_index.wrapping_add(1);
        if !inner.by_index.contains_key(&index) {
            return index;
        }
        if inner.next_index == 0 {
            break;
        }
    }

    (0..=u16::MAX)
        .find(|index| !inner.by_index.contains_key(index))
        .expect("tracker index space exhausted")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn added(id: u32, serial: &str) -> TrackerAdded {
        TrackerAdded {
            source: "test:default".to_string(),
            backend_tracker_id: id,
            serial: Some(serial.to_string()),
            name: format!("Tracker {serial}"),
            model: None,
            battery: Some(90),
            capabilities: vec![],
        }
    }

    #[tokio::test]
    async fn assigns_stable_indices() {
        let registry = Registry::default();
        let a = registry
            .add_tracker(&added(1, "A"), TrackerPrefs::default())
            .await;
        let b = registry
            .add_tracker(&added(2, "B"), TrackerPrefs::default())
            .await;
        assert_ne!(a.index, b.index);

        // The same tracker reconnects with a different backend id.
        let a2 = registry
            .add_tracker(&added(7, "A"), TrackerPrefs::default())
            .await;
        assert_eq!(a.index, a2.index);
        assert_eq!(registry.index_for_backend_id(7).await, Some(a2.index));
        assert_eq!(registry.index_for_backend_id(1).await, None);
    }

    #[tokio::test]
    async fn marks_source_disconnected() {
        let registry = Registry::default();
        registry
            .add_tracker(&added(1, "A"), TrackerPrefs::default())
            .await;
        let changed = registry.mark_source_disconnected("test:default").await;
        assert_eq!(changed.len(), 1);
        assert!(!changed[0].connected);
        assert!(
            registry
                .mark_source_disconnected("test:default")
                .await
                .is_empty()
        );
    }

    #[tokio::test]
    async fn marks_stale_trackers_disconnected() {
        let registry = Registry::default();
        registry
            .add_tracker(&added(1, "A"), TrackerPrefs::default())
            .await;
        registry.touch_pose(1, 1_000).await;

        let changed = registry.stale_trackers(2_000_000_000, 1_000_000_000).await;
        assert_eq!(changed.len(), 1);
        assert!(!changed[0].connected);
        assert!(
            registry
                .stale_trackers(3_000_000_000, 1_000_000_000)
                .await
                .is_empty()
        );

        let revived = registry.mark_connected(1).await.expect("revived info");
        assert!(revived.connected);
        assert!(registry.mark_connected(1).await.is_none());
    }
}

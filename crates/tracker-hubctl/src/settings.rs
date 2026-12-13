use std::path::PathBuf;

pub(crate) const DEFAULT_SAMPLES: u32 = 1500;

fn samples_path() -> Option<PathBuf> {
    let base = std::env::var_os("XDG_CONFIG_HOME")
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("HOME").map(|home| PathBuf::from(home).join(".config")))?;
    Some(base.join("tracker-hub").join("samples"))
}

pub(crate) fn load_samples() -> u32 {
    samples_path()
        .and_then(|path| std::fs::read_to_string(path).ok())
        .and_then(|text| text.trim().parse::<u32>().ok())
        .map(|value| value.clamp(50, 5000))
        .unwrap_or(DEFAULT_SAMPLES)
}

pub(crate) fn save_samples(samples: u32) {
    let Some(path) = samples_path() else {
        return;
    };
    if let Some(parent) = path.parent() {
        let _ = std::fs::create_dir_all(parent);
    }
    let _ = std::fs::write(path, format!("{}\n", samples.clamp(50, 5000)));
}

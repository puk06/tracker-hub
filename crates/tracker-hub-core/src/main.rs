use clap::Parser;
use std::path::PathBuf;
use std::sync::Arc;
use tracker_hub_core::config::Config;
use tracker_hub_core::hub::Hub;

#[derive(Debug, Parser)]
#[command(name = "tracker-hub", version, about = "Tracker Hub daemon")]
struct Args {
    /// Path to a TOML configuration file.
    #[arg(long)]
    config: Option<PathBuf>,

    /// Override the runtime directory (sockets are created here).
    #[arg(long)]
    runtime_dir: Option<PathBuf>,

    /// Log level (trace, debug, info, warn, error).
    #[arg(long)]
    log_level: Option<String>,
}

#[tokio::main]
async fn main() -> anyhow::Result<()> {
    let args = Args::parse();
    let config = Config::load(args.config.as_deref(), args.runtime_dir, args.log_level)?;
    init_tracing(&config.log_level);

    let hub = Arc::new(Hub::new(config).await?);
    hub.run().await
}

fn init_tracing(level: &str) {
    let filter = tracing_subscriber::EnvFilter::try_from_default_env()
        .unwrap_or_else(|_| tracing_subscriber::EnvFilter::new(level));
    let _ = tracing_subscriber::fmt()
        .with_env_filter(filter)
        .with_target(false)
        .try_init();
}

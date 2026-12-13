mod app;
mod client;
mod settings;

use clap::Parser;
use std::path::PathBuf;

#[derive(Debug, Parser)]
#[command(
    name = "tracker-hub-gui",
    version,
    about = "Tracker Hub desktop dashboard"
)]
struct Args {
    /// Consumer socket path.
    #[arg(long)]
    socket: Option<PathBuf>,

    /// Runtime directory containing consumer.sock.
    #[arg(long)]
    runtime_dir: Option<PathBuf>,
}

fn main() -> eframe::Result<()> {
    let args = Args::parse();
    let socket = client::resolve_socket(args.socket, args.runtime_dir);

    let options = eframe::NativeOptions {
        viewport: eframe::egui::ViewportBuilder::default()
            .with_inner_size([1020.0, 760.0])
            .with_min_inner_size([820.0, 560.0])
            .with_title("Tracker Hub"),
        ..Default::default()
    };

    eframe::run_native(
        "Tracker Hub",
        options,
        Box::new(move |cc| Ok(Box::new(app::TrackerHubApp::new(cc, socket)))),
    )
}

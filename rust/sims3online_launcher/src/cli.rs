#![forbid(unsafe_code)]

use std::path::PathBuf;

use crate::config::{UpdateChannel, DEFAULT_HOST_BIND};

pub const DEFAULT_UI_PORT: u16 = 34080;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Command {
    Help(Option<String>),
    Ui(UiOptions),
    Status(StatusOptions),
    Compile(CompileCmdOptions),
    Uninstall(UninstallOptions),
    Sims(SimsOptions),
    Join(JoinOptions),
    Host(HostOptions),
    Update(UpdateOptions),
    Stop(StopOptions),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UiOptions {
    pub port: u16,
    pub open_browser: bool,
    pub data_dir: Option<PathBuf>,
}

impl Default for UiOptions {
    fn default() -> Self {
        Self {
            port: DEFAULT_UI_PORT,
            open_browser: true,
            data_dir: None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct StatusOptions {
    pub json: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct CompileCmdOptions {
    pub game_dir: Option<String>,
    pub profile_dir: Option<String>,
    pub dry_run: bool,
    pub skip_version_check: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct UninstallOptions {
    pub dry_run: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SimsOptions {
    pub server: String,
    pub player: u8,
    pub json: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JoinOptions {
    pub server: String,
    pub sim: String,
    pub player: Option<u8>,
    pub display: Option<String>,
    pub dry_run: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HostOptions {
    pub save: Option<String>,
    pub bind: String,
    pub dry_run: bool,
    pub data_dir: Option<PathBuf>,
}

impl Default for HostOptions {
    fn default() -> Self {
        Self {
            save: None,
            bind: DEFAULT_HOST_BIND.to_string(),
            dry_run: false,
            data_dir: None,
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UpdateAction {
    Check,
    Apply,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdateOptions {
    pub action: UpdateAction,
    pub channel: Option<UpdateChannel>,
    pub version: Option<String>,
    pub releases_url: Option<String>,
    pub json: bool,
    pub data_dir: Option<PathBuf>,
}

#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct StopOptions {
    pub data_dir: Option<PathBuf>,
}

pub fn parse_args(args: &[String]) -> Result<Command, String> {
    if args.is_empty() {
        return Ok(Command::Ui(UiOptions::default()));
    }
    let first = args[0].as_str();
    if matches!(first, "-h" | "--help" | "help") {
        let topic = args.get(1).cloned();
        return Ok(Command::Help(topic));
    }
    if first.starts_with('-') {
        return parse_ui(&args[0..]).map(Command::Ui);
    }
    let rest = &args[1..];
    match first {
        "ui" => parse_ui(rest).map(Command::Ui),
        "status" => parse_status(rest).map(Command::Status),
        "compile" => parse_compile(rest).map(Command::Compile),
        "uninstall" => parse_uninstall(rest).map(Command::Uninstall),
        "sims" => parse_sims(rest).map(Command::Sims),
        "join" => parse_join(rest).map(Command::Join),
        "host" => parse_host(rest).map(Command::Host),
        "update" => parse_update(rest).map(Command::Update),
        "stop" => parse_stop(rest).map(Command::Stop),
        other => Err(format!(
            "unknown subcommand '{other}'. Run `--help` for available commands."
        )),
    }
}

fn parse_ui(args: &[String]) -> Result<UiOptions, String> {
    let mut opts = UiOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "-h" | "--help" => return Err("help requested".to_string()),
            "--port" => {
                let raw = take_value(args, &mut i, "--port")?;
                opts.port = raw
                    .parse::<u16>()
                    .map_err(|_| format!("invalid --port '{raw}'"))?;
            }
            "--no-open" => opts.open_browser = false,
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for ui")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_status(args: &[String]) -> Result<StatusOptions, String> {
    let mut opts = StatusOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--json" => opts.json = true,
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for status")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_compile(args: &[String]) -> Result<CompileCmdOptions, String> {
    let mut opts = CompileCmdOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--game-dir" => opts.game_dir = Some(take_value(args, &mut i, "--game-dir")?),
            "--profile-dir" => opts.profile_dir = Some(take_value(args, &mut i, "--profile-dir")?),
            "--dry-run" => opts.dry_run = true,
            "--skip-version-check" => opts.skip_version_check = true,
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for compile")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_uninstall(args: &[String]) -> Result<UninstallOptions, String> {
    let mut opts = UninstallOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--dry-run" => opts.dry_run = true,
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for uninstall")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_sims(args: &[String]) -> Result<SimsOptions, String> {
    let mut server: Option<String> = None;
    let mut player: u8 = 2;
    let mut json = false;
    let mut data_dir: Option<PathBuf> = None;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--server" => server = Some(take_value(args, &mut i, "--server")?),
            "--player" => {
                let raw = take_value(args, &mut i, "--player")?;
                player = parse_player(&raw)?;
            }
            "--json" => json = true,
            "--data-dir" => data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for sims")),
        }
        i += 1;
    }
    let server = server.ok_or_else(|| "sims requires --server <ip:port>".to_string())?;
    Ok(SimsOptions {
        server,
        player,
        json,
        data_dir,
    })
}

fn parse_join(args: &[String]) -> Result<JoinOptions, String> {
    let mut server: Option<String> = None;
    let mut sim: Option<String> = None;
    let mut player: Option<u8> = None;
    let mut display: Option<String> = None;
    let mut dry_run = false;
    let mut data_dir: Option<PathBuf> = None;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--server" => server = Some(take_value(args, &mut i, "--server")?),
            "--sim" => sim = Some(take_value(args, &mut i, "--sim")?),
            "--player" => {
                let raw = take_value(args, &mut i, "--player")?;
                player = Some(parse_player(&raw)?);
            }
            "--display" => display = Some(take_value(args, &mut i, "--display")?),
            "--dry-run" => dry_run = true,
            "--data-dir" => data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for join")),
        }
        i += 1;
    }
    let server = server.ok_or_else(|| "join requires --server <ip:port>".to_string())?;
    let sim = sim.ok_or_else(|| "join requires --sim <name|id>".to_string())?;
    Ok(JoinOptions {
        server,
        sim,
        player,
        display,
        dry_run,
        data_dir,
    })
}

fn parse_host(args: &[String]) -> Result<HostOptions, String> {
    let mut opts = HostOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--save" => opts.save = Some(take_value(args, &mut i, "--save")?),
            "--bind" => opts.bind = take_value(args, &mut i, "--bind")?,
            "--dry-run" => opts.dry_run = true,
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for host")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_update(args: &[String]) -> Result<UpdateOptions, String> {
    let Some(sub) = args.first().map(String::as_str) else {
        return Err("update requires 'check' or 'apply'".to_string());
    };
    let action = match sub {
        "check" => UpdateAction::Check,
        "apply" => UpdateAction::Apply,
        other => return Err(format!("unknown update subcommand '{other}' (expected check|apply)")),
    };
    let mut channel: Option<UpdateChannel> = None;
    let mut version: Option<String> = None;
    let mut releases_url: Option<String> = None;
    let mut json = false;
    let mut data_dir: Option<PathBuf> = None;
    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--channel" => {
                let raw = take_value(args, &mut i, "--channel")?;
                channel = Some(UpdateChannel::from_str(&raw)?);
            }
            "--version" => version = Some(take_value(args, &mut i, "--version")?),
            "--releases-url" => releases_url = Some(take_value(args, &mut i, "--releases-url")?),
            "--json" => json = true,
            "--data-dir" => data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for update")),
        }
        i += 1;
    }
    Ok(UpdateOptions {
        action,
        channel,
        version,
        releases_url,
        json,
        data_dir,
    })
}

fn parse_stop(args: &[String]) -> Result<StopOptions, String> {
    let mut opts = StopOptions::default();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--data-dir" => opts.data_dir = Some(PathBuf::from(take_value(args, &mut i, "--data-dir")?)),
            other => return Err(format!("unknown option '{other}' for stop")),
        }
        i += 1;
    }
    Ok(opts)
}

fn parse_player(raw: &str) -> Result<u8, String> {
    let n = raw
        .parse::<u8>()
        .map_err(|_| format!("invalid --player '{raw}' (expected 1..16)"))?;
    if !(1..=16).contains(&n) {
        return Err(format!("--player must be between 1 and 16, got {n}"));
    }
    Ok(n)
}

fn take_value(args: &[String], index: &mut usize, flag: &str) -> Result<String, String> {
    if *index + 1 >= args.len() {
        return Err(format!("missing value for {flag}"));
    }
    *index += 1;
    Ok(args[*index].clone())
}

pub fn help_text(topic: Option<&str>) -> String {
    let header = "Sims3Online Launcher — player & host launcher (pure Rust std)\n\n";
    let all = "\
USAGE:
  sims3online_launcher [ui] [--port 34080] [--no-open] [--data-dir <dir>]
  sims3online_launcher status [--json] [--data-dir <dir>]
  sims3online_launcher compile [--game-dir <dir>] [--profile-dir <dir>] [--dry-run] [--data-dir <dir>]
  sims3online_launcher uninstall [--dry-run] [--data-dir <dir>]
  sims3online_launcher sims --server <ip:port> [--player <n>] [--json] [--data-dir <dir>]
  sims3online_launcher join --server <ip:port> --sim <name|id> [--player <n>] [--display <name>] [--dry-run] [--data-dir <dir>]
  sims3online_launcher host [--save <name.sims3>] [--bind <ip:port>] [--dry-run] [--data-dir <dir>]
  sims3online_launcher update check|apply [--channel stable|beta] [--version <tag>] [--releases-url <url>] [--json] [--data-dir <dir>]
  sims3online_launcher stop [--data-dir <dir>]
";
    match topic {
        Some(t) => format!("{header}Help topic '{t}':\n\n{all}"),
        None => format!("{header}{all}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn s(items: &[&str]) -> Vec<String> {
        items.iter().map(|x| (*x).to_string()).collect()
    }

    #[test]
    fn parses_all_player_cli_subcommands() {
        assert_eq!(parse_args(&[]).unwrap(), Command::Ui(UiOptions::default()));
        assert_eq!(
            parse_args(&s(&["ui", "--port", "34100", "--no-open", "--data-dir", "C:\\Data"]))
                .unwrap(),
            Command::Ui(UiOptions {
                port: 34100,
                open_browser: false,
                data_dir: Some(PathBuf::from("C:\\Data")),
            })
        );
        assert!(matches!(
            parse_args(&s(&["status", "--json"])).unwrap(),
            Command::Status(StatusOptions { json: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["compile", "--dry-run"])).unwrap(),
            Command::Compile(CompileCmdOptions { dry_run: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["uninstall", "--dry-run"])).unwrap(),
            Command::Uninstall(UninstallOptions { dry_run: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["sims", "--server", "100.64.0.1:34019", "--json"])).unwrap(),
            Command::Sims(SimsOptions { json: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["join", "--server", "100.64.0.1:34019", "--sim", "Agnes", "--dry-run"]))
                .unwrap(),
            Command::Join(JoinOptions { dry_run: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["host", "--save", "Sunset Valley.sims3", "--bind", "0.0.0.0:34019", "--dry-run"]))
                .unwrap(),
            Command::Host(HostOptions { dry_run: true, .. })
        ));
        assert!(matches!(
            parse_args(&s(&["update", "check", "--channel", "beta"])).unwrap(),
            Command::Update(UpdateOptions {
                action: UpdateAction::Check,
                channel: Some(UpdateChannel::Beta),
                ..
            })
        ));
        assert!(matches!(parse_args(&s(&["stop"])).unwrap(), Command::Stop(_)));
    }

    #[test]
    fn rejects_missing_required_flags() {
        assert!(parse_args(&s(&["sims"])).is_err());
        assert!(parse_args(&s(&["join", "--server", "127.0.0.1:34019"])).is_err());
        assert!(parse_args(&s(&["update"])).is_err());
        assert!(parse_args(&s(&["update", "check", "--channel", "nightly"])).is_err());
    }
}

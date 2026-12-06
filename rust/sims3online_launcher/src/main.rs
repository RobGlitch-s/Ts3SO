#![forbid(unsafe_code)]

mod cli;
mod compiler;
mod config;
mod game_detect;
mod http;
mod json;
mod logs;
mod roster_json;
mod server;
mod session;
mod sha256;
mod updater;
mod wire;

use std::env;
use std::process::ExitCode;
use std::time::Duration;

use crate::cli::{Command as CliCommand, UpdateAction};
use crate::compiler::CompileOptions;
use crate::json::{JsonObj, JsonValue};
use crate::logs::LogStore;
use crate::session::{HostRequest, JoinRequest, SessionManager};
use crate::updater::{SystemHttpTransport, APP_VERSION};

fn main() -> ExitCode {
    let raw_args: Vec<String> = env::args().skip(1).collect();
    let parsed = match cli::parse_args(&raw_args) {
        Ok(cmd) => cmd,
        Err(err) => {
            eprintln!("error: {err}");
            return ExitCode::from(2);
        }
    };

    match run_command(parsed) {
        Ok(code) => ExitCode::from(code),
        Err(err) => {
            eprintln!("error: {err}");
            ExitCode::from(1)
        }
    }
}

fn run_command(cmd: CliCommand) -> Result<u8, String> {
    let repo_root = game_detect::find_optional_repo_root();
    match cmd {
        CliCommand::Help(topic) => {
            print!("{}", cli::help_text(topic.as_deref()));
            Ok(0)
        }
        CliCommand::Ui(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            server::run_ui_server(&data_dir, repo_root.as_deref(), opts.port, opts.open_browser)?;
            Ok(0)
        }
        CliCommand::Status(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let cfg = config::load_config(&data_dir)?;
            let det = game_detect::detect_environment(&cfg, &data_dir, repo_root.as_deref());
            if opts.json {
                let out = JsonObj::new()
                    .insert("version", APP_VERSION)
                    .insert("data_dir", data_dir.display().to_string())
                    .insert("config", cfg.to_json())
                    .insert("detection", det.to_json())
                    .build();
                println!("{}", out.to_json_pretty());
            } else {
                println!("Sims3Online Launcher v{APP_VERSION}");
                println!("Data folder : {}", data_dir.display());
                println!(
                    "The Sims 3  : {} ({})",
                    det.game.game_dir.as_deref().unwrap_or("not detected"),
                    if det.game.version_ok {
                        "1.67 verified"
                    } else if det.game.detected {
                        "version mismatch"
                    } else {
                        "missing"
                    }
                );
                println!(
                    "Profile     : {} (ready: {})",
                    det.profile.profile_dir.as_deref().unwrap_or("not detected"),
                    det.profile.ready_to_play
                );
                println!(
                    "Runtime kit : compiler={}, host={}, join={}",
                    det.runtime.compiler_ready, det.runtime.host_ready, det.runtime.join_ready
                );
                println!(
                    "Saves       : {}",
                    if det.profile.saves.is_empty() {
                        "(none)".to_string()
                    } else {
                        det.profile.saves.join(", ")
                    }
                );
            }
            Ok(0)
        }
        CliCommand::Compile(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let cfg = config::load_config(&data_dir)?;
            let plan = compiler::plan_compile(
                &cfg,
                &data_dir,
                repo_root.as_deref(),
                &CompileOptions {
                    game_dir: opts.game_dir,
                    profile_dir: opts.profile_dir,
                    dry_run: opts.dry_run,
                    skip_version_check: opts.skip_version_check,
                },
            )?;
            let logs = LogStore::default();
            let jid = logs.try_start_job("compile", plan.dry_run)?;
            compiler::execute_compile_plan(&plan, &logs, jid, true)?;
            Ok(0)
        }
        CliCommand::Uninstall(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let cfg = config::load_config(&data_dir)?;
            let plan =
                compiler::plan_uninstall(&cfg, &data_dir, repo_root.as_deref(), opts.dry_run)?;
            let logs = LogStore::default();
            let jid = logs.try_start_job("uninstall", plan.dry_run)?;
            compiler::execute_compile_plan(&plan, &logs, jid, true)?;
            Ok(0)
        }
        CliCommand::Sims(opts) => {
            let _data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let sims = wire::query_server_sims(&opts.server, opts.player, Duration::from_secs(15))?;
            if opts.json {
                let items: Vec<JsonValue> = sims.iter().map(wire::SimInfo::to_json).collect();
                let payload = JsonObj::new()
                    .insert("server", opts.server.as_str())
                    .insert("count", items.len())
                    .insert("sims", JsonValue::Array(items))
                    .build();
                println!("{}", payload.to_json_pretty());
            } else if sims.is_empty() {
                println!("No Sims returned by {}.", opts.server);
            } else {
                for sim in &sims {
                    let owner = sim.owner.as_deref().unwrap_or("available");
                    println!("{}\t{}\towner={owner}", sim.id, sim.name);
                }
            }
            Ok(0)
        }
        CliCommand::Join(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let mut cfg = config::load_config(&data_dir)?;
            let player = opts.player.unwrap_or(cfg.player_slot);
            let display = opts
                .display
                .clone()
                .unwrap_or_else(|| cfg.player_name.clone());
            let mgr = SessionManager::default();
            let plan = mgr.plan_join(
                &cfg,
                &data_dir,
                repo_root.as_deref(),
                &JoinRequest {
                    server: opts.server.clone(),
                    sim: opts.sim,
                    player,
                    display,
                    dry_run: opts.dry_run,
                },
            )?;
            if !opts.dry_run {
                cfg.record_recent_server(&opts.server);
                cfg.player_slot = player;
                let _ = config::save_config(&data_dir, &cfg);
            }
            let logs = LogStore::default();
            let jid = logs.try_start_job("join", plan.dry_run)?;
            mgr.start_planned(&plan, &data_dir, &logs, jid, true)?;
            Ok(0)
        }
        CliCommand::Host(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let mut cfg = config::load_config(&data_dir)?;
            let save = opts.save.unwrap_or_else(|| cfg.last_save.clone());
            let mgr = SessionManager::default();
            let plan = mgr.plan_host(
                &cfg,
                &data_dir,
                repo_root.as_deref(),
                &HostRequest {
                    save: save.clone(),
                    bind: opts.bind.clone(),
                    dry_run: opts.dry_run,
                },
            )?;
            if !opts.dry_run {
                if !save.is_empty() {
                    cfg.last_save = save;
                }
                cfg.host_bind = opts.bind;
                let _ = config::save_config(&data_dir, &cfg);
            }
            if let Some(share) = &plan.share_address {
                println!("Share with friends: {share}");
            }
            let logs = LogStore::default();
            let jid = logs.try_start_job("host", plan.dry_run)?;
            mgr.start_planned(&plan, &data_dir, &logs, jid, true)?;
            Ok(0)
        }
        CliCommand::Update(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let cfg = config::load_config(&data_dir)?;
            match opts.action {
                UpdateAction::Check => {
                    let res = updater::check_for_updates(
                        &cfg,
                        opts.channel,
                        opts.releases_url.as_deref(),
                        &SystemHttpTransport,
                    )?;
                    if opts.json {
                        println!("{}", res.to_json().to_json_pretty());
                    } else {
                        println!("{}", res.message);
                        for rel in &res.releases {
                            println!("  {} [{}] {}", rel.tag_name, rel.channel().as_str(), rel.name);
                        }
                    }
                }
                UpdateAction::Apply => {
                    let applied = updater::apply_update(
                        &cfg,
                        &data_dir,
                        opts.channel,
                        opts.version.as_deref(),
                        opts.releases_url.as_deref(),
                        &SystemHttpTransport,
                    )?;
                    if opts.json {
                        println!("{}", applied.to_json().to_json_pretty());
                    } else {
                        println!(
                            "Updated to {} (SHA-256 {} verified) -> {}",
                            applied.version, applied.sha256, applied.runtime_dir
                        );
                        if let Some(script) = applied.self_update_script {
                            println!("Launcher binary staged; run '{script}' after exit to swap executable.");
                        }
                    }
                }
            }
            Ok(0)
        }
        CliCommand::Stop(opts) => {
            let data_dir = config::resolve_data_dir(opts.data_dir.as_deref());
            let mgr = SessionManager::default();
            match mgr.stop(&data_dir)? {
                Some(pid) => println!("Stopped Sims3Online session (PID {pid})."),
                None => println!("No active Sims3Online session tracked."),
            }
            Ok(0)
        }
    }
}

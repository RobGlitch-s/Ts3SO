#![forbid(unsafe_code)]

use std::io::{BufRead, BufReader};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::thread;

use crate::config::{find_pwsh_or_powershell, LauncherConfig};
use crate::game_detect::{detect_environment, EnvironmentDetection};
use crate::json::{JsonObj, JsonValue};
use crate::logs::{LogStore, LogStream};

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CompileOptions {
    pub game_dir: Option<String>,
    pub profile_dir: Option<String>,
    pub dry_run: bool,
    pub skip_version_check: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlannedInvocation {
    pub label: String,
    pub program: String,
    pub args: Vec<String>,
    pub working_dir: String,
}

impl PlannedInvocation {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("label", self.label.as_str())
            .insert("program", self.program.as_str())
            .insert("args", JsonValue::from_str_slice(&self.args))
            .insert("working_dir", self.working_dir.as_str())
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct CompilePlan {
    pub dry_run: bool,
    pub game_dir: String,
    pub profile_dir: String,
    pub data_dir: String,
    pub kit_dir: String,
    pub steps: Vec<PlannedInvocation>,
    pub notes: Vec<String>,
}

impl CompilePlan {
    pub fn to_json(&self) -> JsonValue {
        let steps = self.steps.iter().map(PlannedInvocation::to_json).collect();
        JsonObj::new()
            .insert("dry_run", self.dry_run)
            .insert("game_dir", self.game_dir.as_str())
            .insert("profile_dir", self.profile_dir.as_str())
            .insert("data_dir", self.data_dir.as_str())
            .insert("kit_dir", self.kit_dir.as_str())
            .insert("steps", JsonValue::Array(steps))
            .insert("notes", JsonValue::from_str_slice(&self.notes))
            .build()
    }
}

/// Builds a clean-room local game compilation plan (`install.ps1` + `build-fork.ps1`).
pub fn plan_compile(
    cfg: &LauncherConfig,
    data_dir: &Path,
    repo_root: Option<&Path>,
    opts: &CompileOptions,
) -> Result<CompilePlan, String> {
    let mut effective_cfg = cfg.clone();
    if let Some(g) = opts.game_dir.as_deref().filter(|s| !s.trim().is_empty()) {
        effective_cfg.game_dir = Some(g.trim().to_string());
    }
    if let Some(p) = opts.profile_dir.as_deref().filter(|s| !s.trim().is_empty()) {
        effective_cfg.profile_dir = Some(p.trim().to_string());
    }

    let env_info: EnvironmentDetection = detect_environment(&effective_cfg, data_dir, repo_root);

    let game_dir = env_info.game.game_dir.clone().ok_or_else(|| {
        "The Sims 3 (1.67) install folder was not found. Set your game folder in Game Setup or Settings first."
            .to_string()
    })?;
    if !env_info.game.detected {
        return Err(env_info.game.message);
    }
    if !env_info.game.version_ok && !opts.skip_version_check {
        return Err(format!(
            "{} SimsOnline requires an unmodified The Sims 3 1.67 (Steam) install (in Steam: Properties -> Installed Files -> Verify integrity).",
            env_info.game.message
        ));
    }

    let profile_dir = env_info.profile.profile_dir.clone().ok_or_else(|| {
        "No 'Documents\\Electronic Arts\\The Sims 3' profile folder found. Launch The Sims 3 once to the main menu, quit, and try again."
            .to_string()
    })?;

    let install_ps1 = env_info.runtime.install_ps1.clone().ok_or_else(|| {
        "Compiler kit script 'install.ps1' was not found. Check for updates in the Updates tab or set Runtime Directory in Settings."
            .to_string()
    })?;
    let build_fork_ps1 = env_info.runtime.build_fork_ps1.clone().ok_or_else(|| {
        "Compiler kit script 'build-fork.ps1' was not found. Check for updates in the Updates tab or set Runtime Directory in Settings."
            .to_string()
    })?;
    let kit_dir = env_info
        .runtime
        .kit_dir
        .clone()
        .unwrap_or_else(|| data_dir.display().to_string());

    if !opts.dry_run {
        let manifest_path = Path::new(&kit_dir).join("manifest.json");
        let patch_path = Path::new(&kit_dir)
            .join("fork-builder")
            .join("fork-patch.json");
        if !manifest_path.is_file() || !patch_path.is_file() {
            return Err(format!(
                "Runtime compiler kit in '{}' is incomplete (missing manifest.json or fork-builder/fork-patch.json). Download a release kit from Updates first.",
                kit_dir
            ));
        }
    }

    let ps = find_pwsh_or_powershell()
        .map(|p| p.display().to_string())
        .unwrap_or_else(|| "powershell".to_string());
    let data_dir_str = data_dir.display().to_string();

    let mut install_args = vec![
        "-NoProfile".to_string(),
        "-ExecutionPolicy".to_string(),
        "Bypass".to_string(),
        "-File".to_string(),
        install_ps1,
        "-GameDir".to_string(),
        game_dir.clone(),
        "-ProfileDir".to_string(),
        profile_dir.clone(),
        "-InstallDir".to_string(),
        data_dir_str.clone(),
        "-NoShortcut".to_string(),
    ];
    if opts.skip_version_check {
        install_args.push("-SkipVersionCheck".to_string());
    }

    let mut build_args = vec![
        "-NoProfile".to_string(),
        "-ExecutionPolicy".to_string(),
        "Bypass".to_string(),
        "-File".to_string(),
        build_fork_ps1,
        "-GameDir".to_string(),
        game_dir.clone(),
        "-ProfileDir".to_string(),
        profile_dir.clone(),
        "-InstallDir".to_string(),
        data_dir_str.clone(),
    ];
    if opts.skip_version_check {
        build_args.push("-SkipVersionCheck".to_string());
    }

    let steps = vec![
        PlannedInvocation {
            label: "Install clean-room hooks & host mod".to_string(),
            program: ps.clone(),
            args: install_args,
            working_dir: kit_dir.clone(),
        },
        PlannedInvocation {
            label: "Compile patched gameplay assembly from local TS3 1.67".to_string(),
            program: ps,
            args: build_args,
            working_dir: kit_dir.clone(),
        },
    ];

    let notes = vec![
        "Zero EA game files are distributed; your PC compiles SimsOnlineGameplay02Cold.package locally from your own TS3 1.67 install.".to_string(),
        "Base TS3W.exe and all 10 extracted script assemblies are SHA-256 verified before patching.".to_string(),
        "Existing files are backed up with '.simsonline-backup' so Uninstall / Restore reverts cleanly.".to_string(),
    ];

    Ok(CompilePlan {
        dry_run: opts.dry_run,
        game_dir,
        profile_dir,
        data_dir: data_dir_str,
        kit_dir,
        steps,
        notes,
    })
}

/// Plans clean restore/uninstall via `uninstall.ps1`.
pub fn plan_uninstall(
    cfg: &LauncherConfig,
    data_dir: &Path,
    repo_root: Option<&Path>,
    dry_run: bool,
) -> Result<CompilePlan, String> {
    let env_info = detect_environment(cfg, data_dir, repo_root);
    let data_uninstall = data_dir.join("uninstall.ps1");
    let uninstall_ps1 = if data_uninstall.is_file() {
        data_uninstall
    } else if let Some(path) = env_info.runtime.uninstall_ps1.as_deref() {
        PathBuf::from(path)
    } else {
        return Err(
            "No 'uninstall.ps1' script found in the launcher data directory or runtime kit."
                .to_string(),
        );
    };

    let installed_record = data_dir.join("installed.json");
    if !dry_run && !installed_record.is_file() {
        return Err(format!(
            "Nothing to restore: no install record found at '{}'.",
            installed_record.display()
        ));
    }

    let ps = find_pwsh_or_powershell()
        .map(|p| p.display().to_string())
        .unwrap_or_else(|| "powershell".to_string());
    let work_dir = uninstall_ps1
        .parent()
        .unwrap_or(data_dir)
        .display()
        .to_string();

    let step = PlannedInvocation {
        label: "Restore backed-up game files and remove SimsOnline mods".to_string(),
        program: ps,
        args: vec![
            "-NoProfile".to_string(),
            "-ExecutionPolicy".to_string(),
            "Bypass".to_string(),
            "-File".to_string(),
            uninstall_ps1.display().to_string(),
            "-KeepInstall".to_string(),
        ],
        working_dir: work_dir.clone(),
    };

    Ok(CompilePlan {
        dry_run,
        game_dir: env_info.game.game_dir.unwrap_or_default(),
        profile_dir: env_info.profile.profile_dir.unwrap_or_default(),
        data_dir: data_dir.display().to_string(),
        kit_dir: work_dir,
        steps: vec![step],
        notes: vec![
            "Restores any replaced files from '.simsonline-backup' and removes added SimLink/mod files; saves are left untouched.".to_string(),
        ],
    })
}

/// Maps raw `install.ps1` / `build-fork.ps1` / `uninstall.ps1` output to a friendly player stage label.
pub fn parse_friendly_compile_stage(line: &str) -> Option<&'static str> {
    let lower = line.to_ascii_lowercase();
    if lower.contains("kit ") && lower.contains(" is whole") {
        Some("Verifying kit integrity")
    } else if lower.contains("builder is whole") {
        Some("Verified clean-room compiler tools")
    } else if lower.contains("hash ok") || lower.contains("ts3w.exe 1.67") {
        Some("Verified The Sims 3 1.67")
    } else if lower.contains("extracting the game's script assemblies") {
        Some("Extracting game assemblies")
    } else if lower.contains("assemblies match") {
        Some("Verified 10/10 game assemblies")
    } else if lower.contains("decompiling sims3gameplaysystems") {
        Some("Decompiling Sims3GameplaySystems (about 1 minute)")
    } else if lower.contains("applying simsonline's changes") {
        Some("Applying SimsOnline patches & hooks")
    } else if lower.contains("compiling (roslyn") {
        Some("Compiling patched game assembly")
    } else if lower.contains("fork built:") {
        Some("Verified deterministic fork SHA-256")
    } else if lower.contains("packed:") {
        Some("Packing SimsOnlineGameplay02Cold.package")
    } else if lower.contains("restored") || lower.contains("removed") {
        Some("Restoring game files")
    } else if lower.contains("done in ") || lower.ends_with("done.") {
        Some("Complete")
    } else {
        None
    }
}

/// Executes a `CompilePlan` synchronously, streaming output and friendly stages into `LogStore`.
pub fn execute_compile_plan(
    plan: &CompilePlan,
    logs: &LogStore,
    job_id: u64,
    echo_stdout: bool,
) -> Result<(), String> {
    if plan.dry_run {
        logs.push(job_id, LogStream::Meta, "dry-run: no files will be modified");
        for note in &plan.notes {
            logs.push(job_id, LogStream::Meta, note.clone());
        }
        for step in &plan.steps {
            let line = format!("[dry-run] {} -> {} {}", step.label, step.program, step.args.join(" "));
            logs.push(job_id, LogStream::Stdout, &line);
            if echo_stdout {
                println!("{line}");
            }
        }
        logs.push(job_id, LogStream::Meta, "dry-run complete");
        return Ok(());
    }

    for step in &plan.steps {
        logs.push(job_id, LogStream::Meta, format!("Starting: {}", step.label));
        if echo_stdout {
            println!("==> {}", step.label);
        }
        let mut child = Command::new(&step.program)
            .args(&step.args)
            .current_dir(&step.working_dir)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(|e| format!("failed to launch '{}': {e}", step.program))?;

        let stdout = child.stdout.take();
        let stderr = child.stderr.take();

        let logs_out = logs.clone();
        let out_handle = thread::spawn(move || {
            if let Some(out) = stdout {
                let reader = BufReader::new(out);
                for line in reader.lines().map_while(Result::ok) {
                    if let Some(stage) = parse_friendly_compile_stage(&line) {
                        logs_out.set_stage(job_id, stage);
                    }
                    if echo_stdout {
                        println!("{line}");
                    }
                    logs_out.push(job_id, LogStream::Stdout, line);
                }
            }
        });

        let logs_err = logs.clone();
        let err_handle = thread::spawn(move || {
            if let Some(err) = stderr {
                let reader = BufReader::new(err);
                for line in reader.lines().map_while(Result::ok) {
                    if echo_stdout {
                        eprintln!("{line}");
                    }
                    logs_err.push(job_id, LogStream::Stderr, line);
                }
            }
        });

        let status = child
            .wait()
            .map_err(|e| format!("failed waiting for '{}': {e}", step.label))?;
        let _ = out_handle.join();
        let _ = err_handle.join();

        if !status.success() {
            return Err(format!(
                "'{}' failed with exit code {}",
                step.label,
                status.code().unwrap_or(1)
            ));
        }
    }

    logs.set_stage(job_id, "Complete");
    logs.push(job_id, LogStream::Meta, "Completed successfully.");
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir_for(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "sims3online_compiler_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    #[test]
    fn plans_compile_dry_run_and_rejects_wrong_ts3_hash() {
        let root = temp_dir_for("plan");
        let game = root.join("Game");
        let profile = root.join("Profile");
        let kit = root.join("Kit");
        let data = root.join("Data");
        fs::create_dir_all(game.join("Game").join("Bin")).unwrap();
        fs::write(game.join("Game").join("Bin").join("TS3W.exe"), b"not-167").unwrap();
        fs::create_dir_all(&profile).unwrap();
        fs::create_dir_all(&kit).unwrap();
        fs::write(kit.join("install.ps1"), b"# stub").unwrap();
        fs::write(kit.join("build-fork.ps1"), b"# stub").unwrap();
        fs::write(kit.join("uninstall.ps1"), b"# stub").unwrap();

        let cfg = LauncherConfig {
            game_dir: Some(game.display().to_string()),
            profile_dir: Some(profile.display().to_string()),
            runtime_dir: Some(kit.display().to_string()),
            ..LauncherConfig::default()
        };

        // Strict version check rejects dummy TS3W.exe cleanly.
        let strict_err = plan_compile(
            &cfg,
            &data,
            None,
            &CompileOptions {
                game_dir: None,
                profile_dir: None,
                dry_run: true,
                skip_version_check: false,
            },
        )
        .unwrap_err();
        assert!(strict_err.contains("1.67"));

        // With skip_version_check in dry_run, builds clean 2-step plan.
        let plan = plan_compile(
            &cfg,
            &data,
            None,
            &CompileOptions {
                game_dir: None,
                profile_dir: None,
                dry_run: true,
                skip_version_check: true,
            },
        )
        .expect("dry-run compile plan");
        assert_eq!(plan.steps.len(), 2);
        assert!(plan.steps[0].args.iter().any(|a| a.ends_with("install.ps1")));
        assert!(plan.steps[1].args.iter().any(|a| a.ends_with("build-fork.ps1")));

        let logs = LogStore::default();
        let jid = logs.try_start_job("compile", true).unwrap();
        execute_compile_plan(&plan, &logs, jid, false).expect("dry-run execute");
        let snap = logs.snapshot_since(0);
        assert!(snap.lines.iter().any(|l| l.line.contains("dry-run complete")));

        // Uninstall dry-run plan works with uninstall.ps1 present.
        let uplan = plan_uninstall(&cfg, &data, None, true).expect("dry-run uninstall plan");
        assert_eq!(uplan.steps.len(), 1);
        assert!(uplan.steps[0].args.iter().any(|a| a == "-KeepInstall"));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn parses_friendly_compile_stages() {
        assert_eq!(
            parse_friendly_compile_stage("[build-fork 12s] decompiling Sims3GameplaySystems (ILSpy 8)"),
            Some("Decompiling Sims3GameplaySystems (about 1 minute)")
        );
        assert_eq!(
            parse_friendly_compile_stage("[build-fork 95s] fork built: sha256 abcdef"),
            Some("Verified deterministic fork SHA-256")
        );
    }
}

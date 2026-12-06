#![forbid(unsafe_code)]

use std::fs;
use std::io::{BufRead, BufReader};
use std::net::UdpSocket;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::config::LauncherConfig;
use crate::game_detect::detect_environment;
use crate::json::{parse_json, JsonObj, JsonValue};
use crate::logs::{LogStore, LogStream};
use crate::wire;

pub const CLIENT_ENV_SET: [(&str, &str); 2] = [
    ("SIMSONLINE_SIMLINK_CLIENT_RING", "1"),
    ("SIMSONLINE_WORLD_FROM_SERVER", "1"),
];

pub const CLIENT_ENV_CLEAR: [&str; 4] = [
    "SIMSONLINE_AUTHORITY_GATE",
    "SIMSONLINE_MIRROR_INTERACTIONS",
    "SIMSONLINE_SIMLINK_SHADOW",
    "SIMSONLINE_SIMLINK_SERVER_RING",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SessionKind {
    Host,
    Client,
}

impl SessionKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Host => "host",
            Self::Client => "client",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HostRequest {
    pub save: String,
    pub bind: String,
    pub dry_run: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JoinRequest {
    pub server: String,
    pub sim: String,
    pub player: u8,
    pub display: String,
    pub dry_run: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlannedProcess {
    pub kind: SessionKind,
    pub program: String,
    pub args: Vec<String>,
    pub working_dir: String,
    pub env_set: Vec<(String, String)>,
    pub env_clear: Vec<String>,
    pub share_address: Option<String>,
    pub resolved_sim: Option<wire::SimInfo>,
    pub state_file: String,
    pub dry_run: bool,
}

impl PlannedProcess {
    pub fn to_json(&self) -> JsonValue {
        let env_set_items: Vec<JsonValue> = self
            .env_set
            .iter()
            .map(|(k, v)| JsonObj::new().insert("key", k.as_str()).insert("value", v.as_str()).build())
            .collect();
        let mut obj = JsonObj::new()
            .insert("kind", self.kind.as_str())
            .insert("program", self.program.as_str())
            .insert("args", JsonValue::from_str_slice(&self.args))
            .insert("working_dir", self.working_dir.as_str())
            .insert("env_set", JsonValue::Array(env_set_items))
            .insert("env_clear", JsonValue::from_str_slice(&self.env_clear))
            .insert_opt_str("share_address", self.share_address.as_deref())
            .insert("state_file", self.state_file.as_str())
            .insert("dry_run", self.dry_run);
        obj = match &self.resolved_sim {
            Some(sim) => obj.insert("resolved_sim", sim.to_json()),
            None => obj.insert("resolved_sim", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActiveSessionInfo {
    pub active: bool,
    pub kind: Option<SessionKind>,
    pub pid: Option<u32>,
    pub stage: String,
    pub endpoint: Option<String>,
    pub share_address: Option<String>,
    pub sim_name: Option<String>,
    pub started_ms: Option<u64>,
    pub last_exit_code: Option<i32>,
    pub error: Option<String>,
    join: Option<JoinRequest>,
    played: bool,
}

impl Default for ActiveSessionInfo {
    fn default() -> Self {
        Self {
            active: false,
            kind: None,
            pid: None,
            stage: "Idle".to_string(),
            endpoint: None,
            share_address: None,
            sim_name: None,
            started_ms: None,
            last_exit_code: None,
            error: None,
            join: None,
            played: false,
        }
    }
}

impl ActiveSessionInfo {
    fn finish(&mut self, code: i32) {
        self.active = false;
        self.pid = None;
        self.last_exit_code = Some(code);
        if code == 0 {
            self.stage = "Stopped".into();
            self.error = None;
        } else if self.kind == Some(SessionKind::Client) {
            self.stage = if self.played { "Disconnected" } else { "Could not join" }.into();
            if self.error.is_none() {
                self.error = Some(if self.played {
                    "The session ended unexpectedly. Rejoin to check whether your Sim is available."
                } else {
                    "The client stopped before you could play. Check the host and game setup, then try again."
                }.into());
            }
        } else {
            self.stage = format!("Exited ({code})");
        }
    }

    pub fn to_json(&self) -> JsonValue {
        let mut obj = JsonObj::new()
            .insert("active", self.active)
            .insert_opt_str("kind", self.kind.map(SessionKind::as_str))
            .insert("stage", self.stage.as_str())
            .insert_opt_str("endpoint", self.endpoint.as_deref())
            .insert_opt_str("share_address", self.share_address.as_deref())
            .insert_opt_str("sim_name", self.sim_name.as_deref())
            .insert_opt_str("error", self.error.as_deref());
        let retry = self.join.as_ref().filter(|_| !self.active && self.last_exit_code.is_some_and(|code| code != 0));
        obj = obj.insert("retry_join", retry.map_or(JsonValue::Null, |join| {
            JsonObj::new()
                .insert("server", join.server.as_str())
                .insert("sim", join.sim.as_str())
                .insert("player", u64::from(join.player))
                .insert("display", join.display.as_str())
                .build()
        }));
        obj = match self.pid {
            Some(pid) => obj.insert("pid", u64::from(pid)),
            None => obj.insert("pid", JsonValue::Null),
        };
        obj = match self.started_ms {
            Some(ms) => obj.insert("started_ms", ms),
            None => obj.insert("started_ms", JsonValue::Null),
        };
        obj = match self.last_exit_code {
            Some(code) => obj.insert("last_exit_code", code),
            None => obj.insert("last_exit_code", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug)]
struct TrackedChild {
    pid: u32,
    child: Child,
}

#[derive(Debug, Default)]
struct SessionInner {
    info: ActiveSessionInfo,
    tracked: Option<TrackedChild>,
    current_job: Option<u64>,
}

/// Manages at most one tracked Host or Join child process at a time.
#[derive(Debug, Clone, Default)]
pub struct SessionManager {
    inner: Arc<Mutex<SessionInner>>,
}

impl SessionManager {
    pub fn snapshot(&self, data_dir: &Path) -> ActiveSessionInfo {
        let Ok(mut guard) = self.inner.lock() else {
            return ActiveSessionInfo::default();
        };
        if let Some(tracked) = guard.tracked.as_mut() {
            if let Ok(Some(status)) = tracked.child.try_wait() {
                let code = status.code().unwrap_or(1);
                guard.info.finish(code);
                guard.tracked = None;
                clear_pid_file(data_dir);
            }
        }
        guard.info.clone()
    }

    pub fn plan_host(
        &self,
        cfg: &LauncherConfig,
        data_dir: &Path,
        repo_root: Option<&Path>,
        req: &HostRequest,
    ) -> Result<PlannedProcess, String> {
        let env_info = detect_environment(cfg, data_dir, repo_root);
        let exe = env_info.runtime.dedicated_server_exe.ok_or_else(|| {
            "SimsOnline.DedicatedServer.exe was not found. Check Updates or Runtime Directory in Settings."
                .to_string()
        })?;
        let ts3 = env_info.game.ts3w_path.ok_or_else(|| {
            "The Sims 3 executable (TS3W.exe) was not found. Configure your Game Folder first."
                .to_string()
        })?;
        let profile = env_info.profile.profile_dir.as_deref().ok_or(
            "The selected Sims 3 profile is unavailable. Choose an existing profile in Settings."
        )?;
        let saves = &env_info.profile.saves;
        let requested = req.save.trim();
        let save = if requested.is_empty() {
            saves.first().ok_or_else(|| format!(
                "There are no saves in {profile}. Save a game in The Sims 3, then refresh the launcher."
            ))?
        } else {
            let with_extension = format!("{requested}.sims3");
            saves.iter().find(|s| s.eq_ignore_ascii_case(requested) || s.eq_ignore_ascii_case(&with_extension))
                .ok_or_else(|| format!("Save '{requested}' is unavailable in {profile}. Refresh and choose an existing save."))?
        };
        #[cfg(windows)]
        if !req.dry_run {
            // The native Windows game loads by save name from its own Documents profile.
            // Redirecting only the controller's checkpoint lookup can select two different worlds.
            let native = crate::game_detect::native_profile_dir().ok_or(
                "The native Sims 3 Documents profile is unavailable. Start The Sims 3 once to create it."
            )?;
            let selected_path = Path::new(profile).canonicalize().map_err(|e| format!("Cannot open the selected profile: {e}"))?;
            let native_path = native.canonicalize().map_err(|e| format!("Cannot open the game's profile: {e}"))?;
            if !selected_path.to_string_lossy().eq_ignore_ascii_case(&native_path.to_string_lossy()) {
                return Err(format!("This game loads host saves from {}. Choose that profile in Settings before hosting.", native.display()));
            }
        }
        let bind = if req.bind.trim().is_empty() {
            cfg.host_bind.clone()
        } else {
            req.bind.trim().to_string()
        };

        let logs_dir = data_dir.join("logs");
        let state_file = logs_dir.join("server.state.json").display().to_string();
        let share_address = Some(compute_share_address(&bind));
        let work_dir = Path::new(&exe)
            .parent()
            .unwrap_or(data_dir)
            .display()
            .to_string();

        Ok(PlannedProcess {
            kind: SessionKind::Host,
            program: exe,
            args: vec![
                "--ts3".to_string(),
                ts3,
                "--save".to_string(),
                save.clone(),
                "--listen".to_string(),
                bind,
                "--state-file".to_string(),
                state_file.clone(),
            ],
            working_dir: work_dir,
            env_set: Vec::new(),
            env_clear: Vec::new(),
            share_address,
            resolved_sim: None,
            state_file,
            dry_run: req.dry_run,
        })
    }

    pub fn plan_join(
        &self,
        cfg: &LauncherConfig,
        data_dir: &Path,
        repo_root: Option<&Path>,
        req: &JoinRequest,
    ) -> Result<PlannedProcess, String> {
        let server = req.server.trim();
        if server.is_empty() || !server.contains(':') {
            return Err("Server address must be <ip>:<port> (e.g. 100.101.102.103:34019).".to_string());
        }
        let sim_query = req.sim.trim();
        if sim_query.is_empty() {
            return Err("Choose a Sim name or enter a Sim ID before joining.".to_string());
        }

        let env_info = detect_environment(cfg, data_dir, repo_root);
        let exe = env_info.runtime.client_exe.ok_or_else(|| {
            "SimsOnline.Client.exe was not found. Check Updates or Runtime Directory in Settings."
                .to_string()
        })?;
        let ts3 = env_info.game.ts3w_path.ok_or_else(|| {
            "The Sims 3 executable (TS3W.exe) was not found. Configure your Game Folder first."
                .to_string()
        })?;
        let profile_dir = env_info.profile.profile_dir.ok_or_else(|| {
            "No 'Documents\\Electronic Arts\\The Sims 3' profile folder found.".to_string()
        })?;
        let saves_dir = PathBuf::from(&profile_dir).join("Saves");

        let (resolved_sim, client_wire) = if req.dry_run {
            let id = if sim_query.bytes().all(|b| b.is_ascii_digit()) {
                sim_query.to_string()
            } else {
                format!("<resolved-from-{sim_query}>")
            };
            let sim = wire::SimInfo {
                id,
                name: sim_query.to_string(),
                owner: None,
            };
            (sim, "line")
        } else {
            let roster = wire::query_server_roster(server, req.player, Duration::from_secs(15))?;
            let sim = wire::resolve_sim_selection(&roster.sims, sim_query, req.player)?;
            (sim, roster.wire)
        };

        let display = if req.display.trim().is_empty() {
            if cfg.player_name.trim().is_empty() {
                format!("player-{}", req.player)
            } else {
                cfg.player_name.trim().to_string()
            }
        } else {
            req.display.trim().to_string()
        };

        let logs_dir = data_dir.join("logs");
        let state_file = logs_dir.join("client.state.json").display().to_string();
        let work_dir = Path::new(&exe)
            .parent()
            .unwrap_or(data_dir)
            .display()
            .to_string();

        let args = vec![
            "--endpoint".to_string(),
            server.to_string(),
            "--wire".to_string(),
            client_wire.to_string(),
            "--player".to_string(),
            req.player.to_string(),
            "--display".to_string(),
            display,
            "--role".to_string(),
            "client".to_string(),
            "--enable-mirror".to_string(),
            "--claim-sim".to_string(),
            resolved_sim.id.clone(),
            "--client-save".to_string(),
            "Sunset Valley.sims3".to_string(),
            "--client-world-from-server".to_string(),
            "--client-ts3".to_string(),
            ts3,
            "--client-saves-dir".to_string(),
            saves_dir.display().to_string(),
            "--state-file".to_string(),
            state_file.clone(),
            "--connect-timeout".to_string(),
            "60".to_string(),
        ];

        let env_set = CLIENT_ENV_SET
            .iter()
            .map(|(k, v)| ((*k).to_string(), (*v).to_string()))
            .collect();
        let env_clear = CLIENT_ENV_CLEAR.iter().map(|s| (*s).to_string()).collect();

        Ok(PlannedProcess {
            kind: SessionKind::Client,
            program: exe,
            args,
            working_dir: work_dir,
            env_set,
            env_clear,
            share_address: None,
            resolved_sim: Some(resolved_sim),
            state_file,
            dry_run: req.dry_run,
        })
    }

    pub fn start_planned(
        &self,
        plan: &PlannedProcess,
        data_dir: &Path,
        logs: &LogStore,
        job_id: u64,
        wait_for_exit: bool,
    ) -> Result<ActiveSessionInfo, String> {
        if plan.dry_run {
            logs.push(
                job_id,
                LogStream::Meta,
                format!("[dry-run] {} {}", plan.program, plan.args.join(" ")),
            );
            for (k, v) in &plan.env_set {
                logs.push(job_id, LogStream::Meta, format!("[dry-run] set {k}={v}"));
            }
            for k in &plan.env_clear {
                logs.push(job_id, LogStream::Meta, format!("[dry-run] unset {k}"));
            }
            if let Some(share) = &plan.share_address {
                logs.push(
                    job_id,
                    LogStream::Meta,
                    format!("[dry-run] share address: {share}"),
                );
            }
            return Ok(ActiveSessionInfo {
                active: false,
                kind: Some(plan.kind),
                pid: None,
                stage: "Dry run complete".to_string(),
                endpoint: extract_arg(&plan.args, "--endpoint")
                    .or_else(|| extract_arg(&plan.args, "--listen")),
                share_address: plan.share_address.clone(),
                sim_name: plan.resolved_sim.as_ref().map(|s| s.name.clone()),
                started_ms: None,
                last_exit_code: Some(0),
                error: None,
                join: None,
                played: false,
            });
        }

        let mut guard = self.inner.lock().map_err(|_| "session lock poisoned".to_string())?;
        let active_kind = guard.info.kind;
        if let Some(tracked) = guard.tracked.as_mut() {
            let tracked_pid = tracked.pid;
            if tracked.child.try_wait().ok().flatten().is_none() {
                return Err(format!(
                    "a {} session (PID {tracked_pid}) is already running. Stop it first.",
                    active_kind.map(SessionKind::as_str).unwrap_or("session")
                ));
            }
            guard.tracked = None;
        }

        fs::create_dir_all(data_dir.join("logs"))
            .map_err(|e| format!("failed creating logs dir: {e}"))?;
        if plan.kind == SessionKind::Client {
            if let Some(saves_dir) = extract_arg(&plan.args, "--client-saves-dir") {
                fs::create_dir_all(&saves_dir)
                    .map_err(|e| format!("failed creating Saves dir '{saves_dir}': {e}"))?;
            }
        }

        let mut cmd = Command::new(&plan.program);
        cmd.args(&plan.args)
            .current_dir(&plan.working_dir)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        for (k, v) in &plan.env_set {
            cmd.env(k, v);
        }
        for k in &plan.env_clear {
            cmd.env_remove(k);
        }

        let mut child = cmd
            .spawn()
            .map_err(|e| format!("failed starting '{}': {e}", plan.program))?;
        let pid = child.id();
        let stdout = child.stdout.take();
        let stderr = child.stderr.take();

        write_pid_file(data_dir, pid, plan.kind);

        let initial_stage = match plan.kind {
            SessionKind::Host => "Starting dedicated server".to_string(),
            SessionKind::Client => "Starting The Sims 3".to_string(),
        };
        let info = ActiveSessionInfo {
            active: true,
            kind: Some(plan.kind),
            pid: Some(pid),
            stage: initial_stage.clone(),
            endpoint: extract_arg(&plan.args, "--endpoint")
                .or_else(|| extract_arg(&plan.args, "--listen")),
            share_address: plan.share_address.clone(),
            sim_name: plan.resolved_sim.as_ref().map(|s| s.name.clone()),
            started_ms: Some(now_ms()),
            last_exit_code: None,
            error: None,
            played: false,
            join: plan.resolved_sim.as_ref().and_then(|sim| Some(JoinRequest {
                server: extract_arg(&plan.args, "--endpoint")?,
                sim: sim.id.clone(),
                player: extract_arg(&plan.args, "--player")?.parse().ok()?,
                display: extract_arg(&plan.args, "--display")?,
                dry_run: false,
            })),
        };

        guard.info = info.clone();
        guard.tracked = Some(TrackedChild { pid, child });
        guard.current_job = Some(job_id);
        drop(guard);
        logs.set_stage(job_id, &initial_stage);
        logs.push(
            job_id,
            LogStream::Meta,
            format!("Started {} (PID {pid})", plan.kind.as_str()),
        );

        let mgr_out = self.clone();
        let logs_out = logs.clone();
        let mut progress = SessionProgress::new(
            plan.kind,
            extract_arg(&plan.args, "--player").and_then(|id| id.parse().ok()),
            extract_arg(&plan.args, "--claim-sim").and_then(|id| id.parse().ok()),
        );
        let out_handle = thread::spawn(move || {
            if let Some(out) = stdout {
                let reader = BufReader::new(out);
                for line in reader.lines().map_while(Result::ok) {
                    if let Some(stage) = progress.observe(&line) {
                        if mgr_out.update_stage(job_id, stage) {
                            logs_out.set_stage(job_id, stage);
                        }
                    }
                    if wait_for_exit {
                        println!("{line}");
                    }
                    logs_out.push(job_id, LogStream::Stdout, line);
                }
            }
        });

        let logs_err = logs.clone();
        let mgr_err = self.clone();
        let err_handle = thread::spawn(move || {
            if let Some(err) = stderr {
                let reader = BufReader::new(err);
                for line in reader.lines().map_while(Result::ok) {
                    if let Some(reason) = line.strip_prefix("IO error: JoinSession refused: ") {
                        mgr_err.note_join_refusal(job_id, reason);
                    }
                    if wait_for_exit {
                        eprintln!("{line}");
                    }
                    logs_err.push(job_id, LogStream::Stderr, line);
                }
            }
        });

        if wait_for_exit {
            let _ = out_handle.join();
            let _ = err_handle.join();
            let code = self.wait_for_tracked(data_dir, job_id)?.unwrap_or(0);
            if code != 0 {
                return Err(format!("session exited with code {code}"));
            }
        } else {
            let mgr_watch = self.clone();
            let data_dir_buf = data_dir.to_path_buf();
            let logs_watch = logs.clone();
            thread::spawn(move || {
                let _ = out_handle.join();
                let _ = err_handle.join();
                if let Ok(Some(code)) = mgr_watch.wait_for_tracked(&data_dir_buf, job_id) {
                    logs_watch.push(
                        job_id,
                        LogStream::Meta,
                        format!("Session ended (exit code {code})"),
                    );
                }
            });
        }

        Ok(info)
    }

    fn note_join_refusal(&self, job_id: u64, reason: &str) {
        let Ok(mut guard) = self.inner.lock() else { return };
        if guard.current_job == Some(job_id) && guard.info.kind == Some(SessionKind::Client)
            && guard.info.last_exit_code != Some(0)
        {
            guard.info.error = Some(format!("The host declined your join request. {}", reason.trim()));
        }
    }

    fn update_stage(&self, job_id: u64, stage: &str) -> bool {
        let Ok(mut guard) = self.inner.lock() else { return false };
        if guard.current_job != Some(job_id) || !guard.info.active { return false; }
        guard.info.stage = stage.into();
        if stage == "Playing" {
            guard.info.played = true;
        }
        true
    }

    fn wait_for_tracked(&self, data_dir: &Path, job_id: u64) -> Result<Option<i32>, String> {
        loop {
            {
                let mut guard = self
                    .inner
                    .lock()
                    .map_err(|_| "session lock poisoned".to_string())?;
                if guard.current_job != Some(job_id) { return Ok(None); }
                let Some(tracked) = guard.tracked.as_mut() else { return Ok(guard.info.last_exit_code); };
                if let Some(status) = tracked
                    .child
                    .try_wait()
                    .map_err(|e| format!("failed checking child status: {e}"))?
                {
                    let code = status.code().unwrap_or(1);
                    guard.info.finish(code);
                    guard.tracked = None;
                    clear_pid_file(data_dir);
                    return Ok(Some(code));
                }
            }
            thread::sleep(Duration::from_millis(150));
        }
    }

    /// Stops ONLY the tracked child PID started by this launcher (never touches unrelated processes).
    pub fn stop(&self, data_dir: &Path) -> Result<Option<u32>, String> {
        let mut guard = self.inner.lock().map_err(|_| "session lock poisoned".to_string())?;
        let stopped_pid = if let Some(tracked) = guard.tracked.as_mut() {
            let pid = tracked.pid;
            terminate_pid_or_child(&mut tracked.child, pid)?;
            guard.tracked = None;
            guard.info.finish(0);
            Some(pid)
        } else if let Some(pid) = read_pid_file(data_dir) {
            terminate_pid(pid)?;
            Some(pid)
        } else {
            None
        };
        clear_pid_file(data_dir);
        Ok(stopped_pid)
    }
}

struct SessionProgress {
    kind: SessionKind,
    player: Option<u64>,
    sim: Option<u64>,
    claim_command: Option<String>,
    early_rejections: std::collections::VecDeque<String>,
    claim_settled: bool,
}

impl SessionProgress {
    fn new(kind: SessionKind, player: Option<u64>, sim: Option<u64>) -> Self {
        Self { kind, player, sim, claim_command: None, early_rejections: Default::default(), claim_settled: false }
    }

    fn observe(&mut self, line: &str) -> Option<&'static str> {
        if self.kind == SessionKind::Host {
            return if line.contains("session-starting") || line.contains("load save") {
                Some("Loading host world")
            } else if line.contains("session-started") || line.contains("Listening") {
                Some("Hosting — friends can join")
            } else {
                None
            };
        }
        // Both wire codecs log ordinary controller records as "[UTC] kind: payload".
        let record = line.strip_prefix('[').and_then(|l| l.split_once("] ")).map_or(line, |(_, r)| r);
        let (kind, payload) = record.split_once(": ")?;
        match kind {
            "client_ts3_starting" => Some("Starting The Sims 3"),
            "world_requested" => Some("Downloading host world"),
            "world_received" => Some("Loading world"),
            "client_ts3_session_ready" => Some("Joining session"),
            "sent" if payload.contains("\"claim_sim\"") => {
                let message = parse_json(payload).ok()?;
                if message.get("command")?.as_str()? != "claim_sim" || self.sim? != exact_id(&message, "simObjectId")? {
                    return None;
                }
                let id = message.get("commandId")?.as_str()?;
                self.claim_command = Some(id.to_owned());
                let rejected = self.early_rejections.iter().any(|early| early.eq_ignore_ascii_case(id));
                self.early_rejections.clear();
                if rejected {
                    self.claim_settled = true;
                    return Some("Sim claim refused");
                }
                None
            }
            "received" => {
                // Avoid scanning or decoding the body of each high-frequency animation frame.
                if let Some((kind, _)) = payload.strip_prefix(r#"{"$type":""#).and_then(|s| s.split_once('"')) {
                    if !matches!(kind, "session_joined" | "sim_claimed" | "sim_released" | "command_rejected") {
                        return None;
                    }
                }
                self.received(&parse_json(payload).ok()?)
            }
            _ => None,
        }
    }

    fn received(&mut self, event: &JsonValue) -> Option<&'static str> {
        match event.get("$type")?.as_str()? {
            "command_rejected" => {
                let id = event.get("commandId")?.as_str()?;
                if self.claim_command.as_ref().is_some_and(|claim| claim.eq_ignore_ascii_case(id)) {
                    self.claim_settled = true;
                    return Some("Sim claim refused");
                }
                if !self.claim_settled && self.claim_command.is_none() {
                    // The socket reader can print the refusal before the writer logs its sent claim.
                    if self.early_rejections.len() == 8 {
                        self.early_rejections.pop_front();
                    }
                    self.early_rejections.push_back(id.to_owned());
                }
                None
            }
            kind if exact_id(event, "playerId")? == self.player? => match kind {
                "session_joined" if !self.claim_settled => Some("Joining session"),
                "sim_claimed" | "sim_released" if exact_id(event, "simObjectId")? == self.sim? => {
                    self.claim_settled = true;
                    Some(if kind == "sim_claimed" { "Playing" } else { "Sim released" })
                }
                _ => None,
            },
            _ => None,
        }
    }
}

fn exact_id(event: &JsonValue, key: &str) -> Option<u64> {
    match event.get(key)? {
        JsonValue::Int(id) => u64::try_from(*id).ok(),
        JsonValue::Uint(id) => Some(*id),
        _ => None,
    }
}

/// Computes a friendly `<ip>:<port>` share address for a host bind string like `0.0.0.0:34019`.
pub fn compute_share_address(bind: &str) -> String {
    let port = bind.rsplit(':').next().unwrap_or("34019");
    let host_part = bind
        .rsplit_once(':')
        .map(|(h, _)| h.trim())
        .unwrap_or("0.0.0.0");

    if host_part != "0.0.0.0" && host_part != "::" && host_part != "[::]" {
        return bind.to_string();
    }

    if let Some(ts_ip) = detect_tailscale_ipv4() {
        return format!("{ts_ip}:{port}");
    }
    if let Some(lan_ip) = detect_primary_lan_ipv4() {
        return format!("{lan_ip}:{port}");
    }
    format!("127.0.0.1:{port}")
}

fn detect_tailscale_ipv4() -> Option<String> {
    let out = Command::new("tailscale").args(["ip", "-4"]).output().ok()?;
    if !out.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&out.stdout);
    text.lines()
        .map(str::trim)
        .find(|line| !line.is_empty() && line.contains('.'))
        .map(ToString::to_string)
}

fn detect_primary_lan_ipv4() -> Option<String> {
    let sock = UdpSocket::bind("0.0.0.0:0").ok()?;
    sock.connect("8.8.8.8:80").ok()?;
    let ip = sock.local_addr().ok()?.ip();
    if ip.is_loopback() || ip.is_unspecified() {
        None
    } else {
        Some(ip.to_string())
    }
}

fn extract_arg(args: &[String], flag: &str) -> Option<String> {
    args.windows(2)
        .find(|w| w[0] == flag)
        .map(|w| w[1].clone())
}

fn pid_file_path(data_dir: &Path) -> PathBuf {
    data_dir.join("session.pid")
}

fn write_pid_file(data_dir: &Path, pid: u32, kind: SessionKind) {
    let _ = fs::create_dir_all(data_dir);
    let _ = fs::write(pid_file_path(data_dir), format!("{pid}\n{}\n", kind.as_str()));
}

fn read_pid_file(data_dir: &Path) -> Option<u32> {
    let raw = fs::read_to_string(pid_file_path(data_dir)).ok()?;
    raw.lines().next()?.trim().parse::<u32>().ok()
}

fn clear_pid_file(data_dir: &Path) {
    let _ = fs::remove_file(pid_file_path(data_dir));
}

fn terminate_pid_or_child(child: &mut Child, pid: u32) -> Result<(), String> {
    #[cfg(windows)]
    {
        let _ = terminate_pid(pid);
        let _ = child.kill();
        let _ = child.wait();
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
        let _ = child.kill();
        let _ = child.wait();
        Ok(())
    }
}

fn terminate_pid(pid: u32) -> Result<(), String> {
    #[cfg(windows)]
    {
        let out = Command::new("taskkill")
            .args(["/PID", &pid.to_string(), "/T", "/F"])
            .output()
            .map_err(|e| format!("failed stopping PID {pid}: {e}"))?;
        if !out.status.success() {
            let stderr = String::from_utf8_lossy(&out.stderr);
            if !stderr.to_ascii_lowercase().contains("not found") {
                return Err(format!("taskkill failed for PID {pid}: {}", stderr.trim()));
            }
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = Command::new("kill")
            .args(["-TERM", &pid.to_string()])
            .status();
        Ok(())
    }
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX))
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn interrupted_join_offers_original_identity_and_a_voluntary_stop_does_not() {
        let mut info = ActiveSessionInfo {
            active: true,
            kind: Some(SessionKind::Client),
            stage: "Sim released".into(),
            played: true,
            join: Some(JoinRequest {
                server: "127.0.0.1:34019".into(),
                sim: "18031287978496800304".into(),
                player: 2,
                display: "Jordan".into(),
                dry_run: false,
            }),
            ..Default::default()
        };
        assert_eq!(info.to_json().get("retry_join"), Some(&JsonValue::Null));
        info.finish(1);
        assert_eq!(info.stage, "Disconnected");
        let snapshot = info.to_json();
        let retry = snapshot.get("retry_join").unwrap();
        assert_eq!(retry.get("sim").and_then(JsonValue::as_str), Some("18031287978496800304"));
        assert_eq!(retry.get("player").and_then(JsonValue::as_u64), Some(2));
        assert_eq!(retry.get("display").and_then(JsonValue::as_str), Some("Jordan"));
        assert_eq!(retry.get("server").and_then(JsonValue::as_str), Some("127.0.0.1:34019"));
        info.finish(0);
        assert_eq!(info.stage, "Stopped");
        assert_eq!(info.to_json().get("retry_join"), Some(&JsonValue::Null));
    }

    #[test]
    fn an_old_controller_cannot_change_or_reap_a_new_join() {
        let manager = SessionManager::default();
        {
            let mut inner = manager.inner.lock().unwrap();
            inner.current_job = Some(2);
            inner.info.active = true;
            inner.info.stage = "Joining session".into();
        }
        assert!(!manager.update_stage(1, "Playing"));
        assert_eq!(manager.wait_for_tracked(Path::new("."), 1).unwrap(), None);
        assert_eq!(manager.snapshot(Path::new(".")).stage, "Joining session");
        assert!(manager.update_stage(2, "Playing"));
    }

    #[test]
    fn the_current_controllers_join_refusal_survives_exit() {
        let manager = SessionManager::default();
        {
            let mut inner = manager.inner.lock().unwrap();
            inner.current_job = Some(2);
            inner.info.active = true;
            inner.info.kind = Some(SessionKind::Client);
        }
        manager.note_join_refusal(1, "From a previous run");
        assert!(manager.snapshot(Path::new(".")).error.is_none());
        manager.note_join_refusal(2, "Player slot unavailable");
        manager.inner.lock().unwrap().info.finish(1);
        let info = manager.snapshot(Path::new("."));
        assert_eq!(info.stage, "Could not join");
        assert_eq!(info.error.as_deref(), Some("The host declined your join request. Player slot unavailable"));
        manager.inner.lock().unwrap().info.finish(0);
        manager.note_join_refusal(2, "From a stopped run");
        assert!(manager.snapshot(Path::new(".")).error.is_none());
    }

    fn temp_dir_for(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "sims3online_session_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    fn player_environment(root: &Path) -> LauncherConfig {
        let game = root.join("Game");
        let profile = root.join("Profile");
        let runtime = root.join("Runtime");
        fs::create_dir_all(game.join("Game").join("Bin")).unwrap();
        fs::write(game.join("Game").join("Bin").join("TS3W.exe"), b"ts3").unwrap();
        fs::create_dir_all(profile.join("Saves").join("Sunset Valley.sims3")).unwrap();
        fs::create_dir_all(&runtime).unwrap();
        fs::write(runtime.join("SimsOnline.DedicatedServer.exe"), b"srv").unwrap();
        fs::write(runtime.join("SimsOnline.Client.exe"), b"cli").unwrap();

        LauncherConfig {
            game_dir: Some(game.display().to_string()),
            profile_dir: Some(profile.display().to_string()),
            runtime_dir: Some(runtime.display().to_string()),
            player_name: "Alice".to_string(),
            ..LauncherConfig::default()
        }
    }

    #[test]
    fn plans_host_and_join_commands_with_exact_flags_and_env() {
        let root = temp_dir_for("plan");
        let cfg = player_environment(&root);
        let data = root.join("Data");
        let mgr = SessionManager::default();
        let host_plan = mgr
            .plan_host(
                &cfg,
                &data,
                None,
                &HostRequest {
                    save: "Sunset Valley.sims3".to_string(),
                    bind: "0.0.0.0:34019".to_string(),
                    dry_run: true,
                },
            )
            .expect("host plan");
        assert!(host_plan.args.windows(2).any(|w| w == ["--listen", "0.0.0.0:34019"]));
        assert!(host_plan.args.windows(2).any(|w| w == ["--save", "Sunset Valley.sims3"]));
        assert!(host_plan.args.iter().any(|a| a == "--state-file"));

        let join_plan = mgr
            .plan_join(
                &cfg,
                &data,
                None,
                &JoinRequest {
                    server: "100.64.0.2:34019".to_string(),
                    sim: "123456".to_string(),
                    player: 2,
                    display: String::new(),
                    dry_run: true,
                },
            )
            .expect("join plan");
        assert!(join_plan.args.windows(2).any(|w| w == ["--wire", "line"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--claim-sim", "123456"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--display", "Alice"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--connect-timeout", "60"]));
        assert!(join_plan.args.iter().any(|a| a == "--enable-mirror"));
        assert!(join_plan.args.iter().any(|a| a == "--client-world-from-server"));
        assert!(join_plan
            .env_set
            .contains(&("SIMSONLINE_SIMLINK_CLIENT_RING".to_string(), "1".to_string())));
        assert!(join_plan
            .env_set
            .contains(&("SIMSONLINE_WORLD_FROM_SERVER".to_string(), "1".to_string())));
        assert!(join_plan
            .env_clear
            .contains(&"SIMSONLINE_AUTHORITY_GATE".to_string()));
        assert!(join_plan
            .env_clear
            .contains(&"SIMSONLINE_SIMLINK_SERVER_RING".to_string()));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn a_real_numeric_join_requires_an_authoritative_roster() {
        let root = temp_dir_for("numeric-roster");
        let cfg = player_environment(&root);
        let request = JoinRequest {
            server: "127.0.0.1:invalid-port".to_string(),
            sim: "18031287978496800304".to_string(),
            player: 2,
            display: "Alice".to_string(),
            dry_run: false,
        };
        let error = SessionManager::default()
            .plan_join(&cfg, &root.join("Data"), None, &request)
            .expect_err("an unverified numeric claim must not reach the client controller");
        assert!(error.contains("invalid server address"), "{error}");
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn client_progress_tracks_only_its_own_player_and_exact_sim() {
        let mut progress = SessionProgress::new(SessionKind::Client, Some(2), Some(18_031_287_978_496_800_304));
        assert_eq!(progress.observe("client_ts3_starting: {}"), Some("Starting The Sims 3"));
        assert_eq!(progress.observe("world_requested: {}"), Some("Downloading host world"));
        assert_eq!(progress.observe("world_received: {}"), Some("Loading world"));
        assert_eq!(progress.observe("client_ts3_session_ready: {}"), Some("Joining session"));
        let joined = r#"[2026-12-04 01:00:00.000Z] received: {"$type":"session_joined","playerId":2}"#;
        assert_eq!(progress.observe(joined), Some("Joining session"));
        for other in [
            r#"received: {"$type":"session_joined","playerId":1}"#,
            r#"received: {"$type":"sim_claimed","playerId":1,"simObjectId":18031287978496800304}"#,
            r#"received: {"$type":"sim_claimed","playerId":2,"simObjectId":18031287978496800305}"#,
            r#"received: {"$type":"sim_claimed","playerId":2,"simObjectId":1.80312879784968e19}"#,
            r#"received: {"$type":"other","note":"sim_claimed","playerId":2,"simObjectId":18031287978496800304}"#,
        ] {
            assert_eq!(progress.observe(other), None);
        }
        assert_eq!(progress.observe(r#"received: {"$type":"sim_claimed","simObjectId":18031287978496800304,"playerId":2}"#), Some("Playing"));
        assert_eq!(progress.observe(joined), None);
        assert_eq!(progress.observe(r#"received: {"$type":"sim_released","simObjectId":18031287978496800304,"playerId":1}"#), None);
        assert_eq!(progress.observe(r#"received: {"$type":"sim_released","simObjectId":18031287978496800304,"playerId":2}"#), Some("Sim released"));
    }

    #[test]
    fn a_claim_refusal_correlates_to_the_requested_command_in_either_log_order() {
        let sent = r#"sent: {"command":"claim_sim","commandId":"A123","simObjectId":17}"#;
        let refused = r#"received: {"$type":"command_rejected","commandId":"a123","reason":"already claimed"}"#;
        let unrelated = r#"received: {"$type":"command_rejected","commandId":"b456","reason":"denied"}"#;
        for (first, second) in [(sent, refused), (refused, sent)] {
            let mut progress = SessionProgress::new(SessionKind::Client, Some(2), Some(17));
            assert_eq!(progress.observe(first), None);
            assert_eq!(progress.observe(unrelated), None);
            assert_eq!(progress.observe(second), Some("Sim claim refused"));
            assert_eq!(progress.observe(r#"received: {"$type":"session_joined","playerId":2}"#), None);
        }
    }
}

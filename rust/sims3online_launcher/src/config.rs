#![forbid(unsafe_code)]

use std::env;
use std::fs;
use std::path::{Path, PathBuf};

use crate::json::{parse_json, JsonObj, JsonValue};

pub const DEFAULT_HOST_BIND: &str = "0.0.0.0:34019";
pub const DEFAULT_RELEASE_REPO: &str = "ObsidianNetwork/Sims3Online";
pub const MAX_RECENT_SERVERS: usize = 8;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum UpdateChannel {
    Stable,
    Beta,
}

impl UpdateChannel {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Stable => "stable",
            Self::Beta => "beta",
        }
    }

    pub fn from_str(raw: &str) -> Result<Self, String> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "stable" => Ok(Self::Stable),
            "beta" => Ok(Self::Beta),
            other => Err(format!(
                "invalid update channel '{other}' (expected 'stable' or 'beta')"
            )),
        }
    }
}

/// Persistent player/host configuration stored at `<data_dir>/launcher.json`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LauncherConfig {
    pub game_dir: Option<String>,
    pub profile_dir: Option<String>,
    pub player_name: String,
    pub player_slot: u8,
    pub last_server: String,
    pub recent_servers: Vec<String>,
    pub host_bind: String,
    pub last_save: String,
    pub update_channel: UpdateChannel,
    pub auto_check_updates: bool,
    pub release_repo: String,
    pub dismissed_release_notes: Option<String>,
    pub runtime_dir: Option<String>,
}

impl Default for LauncherConfig {
    fn default() -> Self {
        Self {
            game_dir: None,
            profile_dir: None,
            player_name: "Player".to_string(),
            player_slot: 2,
            last_server: String::new(),
            recent_servers: Vec::new(),
            host_bind: DEFAULT_HOST_BIND.to_string(),
            last_save: String::new(),
            update_channel: UpdateChannel::Stable,
            auto_check_updates: true,
            release_repo: DEFAULT_RELEASE_REPO.to_string(),
            dismissed_release_notes: None,
            runtime_dir: None,
        }
    }
}

impl LauncherConfig {
    pub fn record_recent_server(&mut self, endpoint: &str) {
        let trimmed = endpoint.trim();
        if trimmed.is_empty() {
            return;
        }
        self.last_server = trimmed.to_string();
        self.recent_servers.retain(|s| s != trimmed);
        self.recent_servers.insert(0, trimmed.to_string());
        if self.recent_servers.len() > MAX_RECENT_SERVERS {
            self.recent_servers.truncate(MAX_RECENT_SERVERS);
        }
    }

    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert_opt_str("game_dir", self.game_dir.as_deref())
            .insert_opt_str("profile_dir", self.profile_dir.as_deref())
            .insert("player_name", self.player_name.as_str())
            .insert("player_slot", self.player_slot)
            .insert("last_server", self.last_server.as_str())
            .insert(
                "recent_servers",
                JsonValue::from_str_slice(&self.recent_servers),
            )
            .insert("host_bind", self.host_bind.as_str())
            .insert("last_save", self.last_save.as_str())
            .insert("update_channel", self.update_channel.as_str())
            .insert("auto_check_updates", self.auto_check_updates)
            .insert("release_repo", self.release_repo.as_str())
            .insert_opt_str(
                "dismissed_release_notes",
                self.dismissed_release_notes.as_deref(),
            )
            .insert_opt_str("runtime_dir", self.runtime_dir.as_deref())
            .build()
    }

    pub fn from_json(val: &JsonValue) -> Result<Self, String> {
        let obj = val
            .as_object()
            .ok_or_else(|| "launcher config must be a JSON object".to_string())?;
        let mut cfg = Self::default();

        if let Some(v) = obj.get("game_dir") {
            cfg.game_dir = opt_nonempty_str(v);
        }
        if let Some(v) = obj.get("profile_dir") {
            cfg.profile_dir = opt_nonempty_str(v);
        }
        if let Some(s) = obj.get("player_name").and_then(JsonValue::as_str) {
            let t = s.trim();
            if !t.is_empty() {
                cfg.player_name = t.to_string();
            }
        }
        if let Some(n) = obj.get("player_slot").and_then(JsonValue::as_u64) {
            if (1..=16).contains(&n) {
                cfg.player_slot = n as u8;
            }
        }
        if let Some(s) = obj.get("last_server").and_then(JsonValue::as_str) {
            cfg.last_server = s.trim().to_string();
        }
        if let Some(arr) = obj.get("recent_servers").and_then(JsonValue::as_array) {
            let mut deduped = Vec::new();
            for item in arr {
                if let Some(s) = item.as_str() {
                    let t = s.trim();
                    if !t.is_empty() && !deduped.iter().any(|x| x == t) {
                        deduped.push(t.to_string());
                        if deduped.len() >= MAX_RECENT_SERVERS {
                            break;
                        }
                    }
                }
            }
            cfg.recent_servers = deduped;
        }
        if let Some(s) = obj.get("host_bind").and_then(JsonValue::as_str) {
            let t = s.trim();
            if !t.is_empty() {
                cfg.host_bind = t.to_string();
            }
        }
        if let Some(s) = obj.get("last_save").and_then(JsonValue::as_str) {
            cfg.last_save = s.trim().to_string();
        }
        if let Some(s) = obj.get("update_channel").and_then(JsonValue::as_str) {
            cfg.update_channel = UpdateChannel::from_str(s)?;
        }
        if let Some(b) = obj.get("auto_check_updates").and_then(JsonValue::as_bool) {
            cfg.auto_check_updates = b;
        }
        if let Some(s) = obj.get("release_repo").and_then(JsonValue::as_str) {
            let t = s.trim();
            if !t.is_empty() {
                cfg.release_repo = t.to_string();
            }
        }
        if let Some(v) = obj.get("dismissed_release_notes") {
            cfg.dismissed_release_notes = opt_nonempty_str(v);
        }
        if let Some(v) = obj.get("runtime_dir") {
            cfg.runtime_dir = opt_nonempty_str(v);
        }

        Ok(cfg)
    }

    pub fn apply_patch(&mut self, patch: &JsonValue) -> Result<(), String> {
        let obj = patch
            .as_object()
            .ok_or_else(|| "config update payload must be a JSON object".to_string())?;
        if let Some(v) = obj.get("game_dir") {
            self.game_dir = opt_nonempty_str(v);
        }
        if let Some(v) = obj.get("profile_dir") {
            self.profile_dir = opt_nonempty_str(v);
        }
        if let Some(v) = obj.get("player_name").and_then(JsonValue::as_str) {
            let t = v.trim();
            if t.is_empty() {
                return Err("player_name cannot be empty".to_string());
            }
            self.player_name = t.to_string();
        }
        if let Some(v) = obj.get("player_slot") {
            let slot = v
                .as_u64()
                .ok_or_else(|| "player_slot must be an integer between 1 and 16".to_string())?;
            if !(1..=16).contains(&slot) {
                return Err("player_slot must be between 1 and 16".to_string());
            }
            self.player_slot = slot as u8;
        }
        if let Some(v) = obj.get("last_server").and_then(JsonValue::as_str) {
            self.last_server = v.trim().to_string();
        }
        if let Some(arr) = obj.get("recent_servers").and_then(JsonValue::as_array) {
            let mut next = Vec::new();
            for item in arr {
                if let Some(s) = item.as_str() {
                    let t = s.trim();
                    if !t.is_empty() && !next.iter().any(|x| x == t) {
                        next.push(t.to_string());
                        if next.len() >= MAX_RECENT_SERVERS {
                            break;
                        }
                    }
                }
            }
            self.recent_servers = next;
        }
        if let Some(v) = obj.get("host_bind").and_then(JsonValue::as_str) {
            let t = v.trim();
            if t.is_empty() {
                return Err("host_bind cannot be empty".to_string());
            }
            self.host_bind = t.to_string();
        }
        if let Some(v) = obj.get("last_save").and_then(JsonValue::as_str) {
            self.last_save = v.trim().to_string();
        }
        if let Some(v) = obj.get("update_channel").and_then(JsonValue::as_str) {
            self.update_channel = UpdateChannel::from_str(v)?;
        }
        if let Some(v) = obj.get("auto_check_updates").and_then(JsonValue::as_bool) {
            self.auto_check_updates = v;
        }
        if let Some(v) = obj.get("release_repo").and_then(JsonValue::as_str) {
            let t = v.trim();
            if !is_valid_github_repo(t) {
                return Err("release_repo must be in 'owner/repo' format".to_string());
            }
            self.release_repo = t.to_string();
        }
        if let Some(v) = obj.get("dismissed_release_notes") {
            self.dismissed_release_notes = opt_nonempty_str(v);
        }
        if let Some(v) = obj.get("runtime_dir") {
            self.runtime_dir = opt_nonempty_str(v);
        }
        Ok(())
    }
}

fn opt_nonempty_str(v: &JsonValue) -> Option<String> {
    v.as_str().map(str::trim).filter(|s| !s.is_empty()).map(ToString::to_string)
}

pub fn is_valid_github_repo(repo: &str) -> bool {
    let Some((owner, name)) = repo.split_once('/') else {
        return false;
    };
    !owner.is_empty()
        && !name.is_empty()
        && !name.contains('/')
        && owner
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.'))
        && name
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || matches!(c, '-' | '_' | '.'))
}

/// Resolves the launcher's persistent data directory (`--data-dir`, `%LOCALAPPDATA%\Sims3Online`, or XDG fallback).
pub fn resolve_data_dir(explicit: Option<&Path>) -> PathBuf {
    if let Some(dir) = explicit {
        return dir.to_path_buf();
    }
    if let Ok(env_dir) = env::var("SIMSONLINE_DATA_DIR") {
        let trimmed = env_dir.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed);
        }
    }
    #[cfg(windows)]
    if let Some(local) = env::var_os("LOCALAPPDATA") {
        let trimmed = local.to_string_lossy().trim().to_string();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("Sims3Online");
        }
    }
    if let Ok(xdg) = env::var("XDG_DATA_HOME") {
        let trimmed = xdg.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed).join("Sims3Online");
        }
    }
    if let Ok(home) = env::var("HOME") {
        let trimmed = home.trim();
        if !trimmed.is_empty() {
            return PathBuf::from(trimmed)
                .join(".local")
                .join("share")
                .join("Sims3Online");
        }
    }
    env::temp_dir().join("Sims3Online")
}

pub fn config_file_path(data_dir: &Path) -> PathBuf {
    data_dir.join("launcher.json")
}

pub fn load_config(data_dir: &Path) -> Result<LauncherConfig, String> {
    let path = config_file_path(data_dir);
    if !path.is_file() {
        return Ok(LauncherConfig::default());
    }
    let raw = fs::read_to_string(&path)
        .map_err(|e| format!("failed reading launcher config '{}': {e}", path.display()))?;
    let val = parse_json(&raw)
        .map_err(|e| format!("failed parsing launcher config '{}': {e}", path.display()))?;
    LauncherConfig::from_json(&val)
}

pub fn save_config(data_dir: &Path, cfg: &LauncherConfig) -> Result<(), String> {
    fs::create_dir_all(data_dir).map_err(|e| {
        format!(
            "failed creating launcher data dir '{}': {e}",
            data_dir.display()
        )
    })?;
    let path = config_file_path(data_dir);
    let tmp = data_dir.join("launcher.json.tmp");
    let content = format!("{}\n", cfg.to_json().to_json_pretty());
    fs::write(&tmp, content)
        .map_err(|e| format!("failed writing temp config '{}': {e}", tmp.display()))?;
    if path.exists() {
        let _ = fs::remove_file(&path);
    }
    fs::rename(&tmp, &path)
        .map_err(|e| format!("failed saving launcher config '{}': {e}", path.display()))?;
    Ok(())
}

/// Resolves an executable on `PATH` resiliently.
pub fn find_executable(name: &str) -> Option<PathBuf> {
    let candidate = Path::new(name);
    if candidate.components().count() > 1 {
        return candidate.is_file().then(|| candidate.to_path_buf());
    }

    if let Some(path_var) = env::var_os("PATH") {
        let raw = path_var.to_string_lossy();
        let sep = if cfg!(windows) { ';' } else { ':' };
        for segment in raw.split(sep) {
            let cleaned = segment.trim().replace('"', "");
            if cleaned.is_empty() {
                continue;
            }
            if let Some(found) = check_exe_in_dir(Path::new(&cleaned), name) {
                return Some(found);
            }
        }
    }

    #[cfg(windows)]
    {
        let extra_dirs = [
            r"C:\Program Files\PowerShell\7",
            r"C:\Windows\System32\WindowsPowerShell\v1.0",
            r"C:\Windows\System32",
        ];
        for dir in extra_dirs {
            if let Some(found) = check_exe_in_dir(Path::new(dir), name) {
                return Some(found);
            }
        }
    }

    None
}

fn check_exe_in_dir(dir: &Path, name: &str) -> Option<PathBuf> {
    let direct = dir.join(name);
    if direct.is_file() {
        return Some(direct);
    }
    #[cfg(windows)]
    if !name.contains('.') {
        for ext in ["exe", "cmd", "bat"] {
            let with_ext = dir.join(format!("{name}.{ext}"));
            if with_ext.is_file() {
                return Some(with_ext);
            }
        }
    }
    None
}

pub fn find_pwsh_or_powershell() -> Option<PathBuf> {
    for cand in ["pwsh", "powershell"] {
        if let Some(exe) = find_executable(cand) {
            return Some(exe);
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir_for(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "sims3online_cfg_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    #[test]
    fn saves_loads_and_caps_recent_servers() {
        let dir = temp_dir_for("roundtrip");
        let mut cfg = LauncherConfig {
            player_name: "Alice".to_string(),
            player_slot: 3,
            update_channel: UpdateChannel::Beta,
            dismissed_release_notes: Some("v0.2.0-beta.1".to_string()),
            ..LauncherConfig::default()
        };
        for i in 1..=10 {
            cfg.record_recent_server(&format!("100.64.0.{i}:34019"));
        }
        // Duplicate existing server moves to front without growing beyond 8.
        cfg.record_recent_server("100.64.0.5:34019");
        assert_eq!(cfg.recent_servers.len(), MAX_RECENT_SERVERS);
        assert_eq!(cfg.recent_servers[0], "100.64.0.5:34019");
        assert_eq!(cfg.last_server, "100.64.0.5:34019");

        save_config(&dir, &cfg).expect("save config");
        let loaded = load_config(&dir).expect("load config");
        assert_eq!(loaded, cfg);

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn returns_default_when_config_missing_and_validates_patches() {
        let dir = temp_dir_for("missing");
        let loaded = load_config(&dir).expect("missing config returns default");
        assert_eq!(loaded, LauncherConfig::default());

        let mut cfg = loaded;
        let bad_repo = parse_json(r#"{"release_repo":"not-a-repo"}"#).unwrap();
        assert!(cfg.apply_patch(&bad_repo).is_err());

        let good_patch =
            parse_json(r#"{"player_name":"Bob","host_bind":"0.0.0.0:34020","update_channel":"beta"}"#)
                .unwrap();
        cfg.apply_patch(&good_patch).expect("apply valid patch");
        assert_eq!(cfg.player_name, "Bob");
        assert_eq!(cfg.host_bind, "0.0.0.0:34020");
        assert_eq!(cfg.update_channel, UpdateChannel::Beta);

        let _ = fs::remove_dir_all(&dir);
    }
}

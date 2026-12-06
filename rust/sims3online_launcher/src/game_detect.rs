#![forbid(unsafe_code)]

use std::env;
use std::fs;
use std::path::{Path, PathBuf};
#[cfg(windows)]
use std::process::Command;

use crate::config::LauncherConfig;
use crate::json::{JsonObj, JsonValue};
use crate::sha256::{constant_time_hex_eq, sha256_file};

pub const EXPECTED_TS3W_SHA256: &str =
    "10b2423e2368e161774462b0ef1960231ad0af298d564a7bb6a6e78c5e880609";

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct GameInstallInfo {
    pub detected: bool,
    pub game_dir: Option<String>,
    pub ts3w_path: Option<String>,
    pub ts3w_sha256: Option<String>,
    pub version_ok: bool,
    pub simlink_asi_installed: bool,
    pub asi_loader_installed: bool,
    pub message: String,
}

impl GameInstallInfo {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("detected", self.detected)
            .insert_opt_str("game_dir", self.game_dir.as_deref())
            .insert_opt_str("ts3w_path", self.ts3w_path.as_deref())
            .insert_opt_str("ts3w_sha256", self.ts3w_sha256.as_deref())
            .insert("expected_ts3w_sha256", EXPECTED_TS3W_SHA256)
            .insert("version_ok", self.version_ok)
            .insert("simlink_asi_installed", self.simlink_asi_installed)
            .insert("asi_loader_installed", self.asi_loader_installed)
            .insert("message", self.message.as_str())
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ProfileInfo {
    pub detected: bool,
    pub profile_dir: Option<String>,
    pub resource_cfg_installed: bool,
    pub fork_package_installed: bool,
    pub host_mod_installed: bool,
    pub saves: Vec<String>,
    pub ready_to_play: bool,
}

impl ProfileInfo {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("detected", self.detected)
            .insert_opt_str("profile_dir", self.profile_dir.as_deref())
            .insert("resource_cfg_installed", self.resource_cfg_installed)
            .insert("fork_package_installed", self.fork_package_installed)
            .insert("host_mod_installed", self.host_mod_installed)
            .insert("saves", JsonValue::from_str_slice(&self.saves))
            .insert("ready_to_play", self.ready_to_play)
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RuntimeToolsInfo {
    pub runtime_dir: Option<String>,
    pub dedicated_server_exe: Option<String>,
    pub client_exe: Option<String>,
    pub build_fork_ps1: Option<String>,
    pub install_ps1: Option<String>,
    pub uninstall_ps1: Option<String>,
    pub kit_dir: Option<String>,
    pub compiler_ready: bool,
    pub host_ready: bool,
    pub join_ready: bool,
}

impl RuntimeToolsInfo {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert_opt_str("runtime_dir", self.runtime_dir.as_deref())
            .insert_opt_str(
                "dedicated_server_exe",
                self.dedicated_server_exe.as_deref(),
            )
            .insert_opt_str("client_exe", self.client_exe.as_deref())
            .insert_opt_str("build_fork_ps1", self.build_fork_ps1.as_deref())
            .insert_opt_str("install_ps1", self.install_ps1.as_deref())
            .insert_opt_str("uninstall_ps1", self.uninstall_ps1.as_deref())
            .insert_opt_str("kit_dir", self.kit_dir.as_deref())
            .insert("compiler_ready", self.compiler_ready)
            .insert("host_ready", self.host_ready)
            .insert("join_ready", self.join_ready)
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EnvironmentDetection {
    pub game: GameInstallInfo,
    pub profile: ProfileInfo,
    pub runtime: RuntimeToolsInfo,
}

impl EnvironmentDetection {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("game", self.game.to_json())
            .insert("profile", self.profile.to_json())
            .insert("runtime", self.runtime.to_json())
            .build()
    }
}

/// Runs full auto-detection across The Sims 3 1.67 install, user profile/saves, clean-room packages, and runtime tools.
pub fn detect_environment(
    cfg: &LauncherConfig,
    data_dir: &Path,
    repo_root: Option<&Path>,
) -> EnvironmentDetection {
    let game_dir = resolve_game_dir(cfg.game_dir.as_deref());
    let game = inspect_game_dir(game_dir.as_deref());

    let profile_dir = resolve_profile_dir(cfg.profile_dir.as_deref());
    let profile = inspect_profile_dir(profile_dir.as_deref(), game.simlink_asi_installed);

    let runtime = discover_runtime_tools(cfg.runtime_dir.as_deref(), data_dir, repo_root);

    EnvironmentDetection {
        game,
        profile,
        runtime,
    }
}

pub fn resolve_game_dir(configured: Option<&str>) -> Option<PathBuf> {
    if let Some(dir) = configured.map(str::trim).filter(|s| !s.is_empty()) {
        return selected_game_root(Path::new(dir));
    }

    if let Ok(env_path) = env::var("SIMSONLINE_TS3_PATH") {
        let p = PathBuf::from(env_path.trim());
        if p.is_file() {
            if let Some(game_root) = p.parent().and_then(Path::parent).and_then(Path::parent) {
                return Some(game_root.to_path_buf());
            }
        } else if ts3w_in_game_dir(&p).is_file() {
            return Some(p);
        }
    }

    #[cfg(windows)]
    {
        if let Some(reg) = find_game_dir_from_registry() {
            return Some(reg);
        }
        let standard = [
            r"C:\Program Files (x86)\Steam\steamapps\common\The Sims 3",
            r"C:\Program Files (x86)\The Sims 3",
            r"C:\Program Files (x86)\Electronic Arts\The Sims 3",
            r"C:\Program Files\EA Games\The Sims 3",
        ];
        for cand in standard {
            let p = PathBuf::from(cand);
            if ts3w_in_game_dir(&p).is_file() {
                return Some(p);
            }
        }
        for letter in 'C'..='Z' {
            let root = PathBuf::from(format!("{letter}:\\"));
            if !root.exists() {
                continue;
            }
            for rel in [
                r"SteamLibrary\steamapps\common\The Sims 3",
                r"Games\The Sims 3",
            ] {
                let p = root.join(rel);
                if ts3w_in_game_dir(&p).is_file() {
                    return Some(p);
                }
            }
        }
    }

    None
}

fn selected_game_root(path: &Path) -> Option<PathBuf> {
    if ts3w_in_game_dir(path).is_file() {
        return Some(path.to_owned());
    }
    // The file picker can supply the executable or its enclosing Game/Bin directory.
    let bin = if path.is_file() {
        if !path.file_name()?.to_str()?.eq_ignore_ascii_case("TS3W.exe") {
            return None;
        }
        path.parent()?
    } else {
        path
    };
    let game = bin.parent()?;
    if !bin.file_name()?.to_str()?.eq_ignore_ascii_case("Bin")
        || !game.file_name()?.to_str()?.eq_ignore_ascii_case("Game")
        || !bin.join("TS3W.exe").is_file()
    {
        return None;
    }
    game.parent().map(Path::to_path_buf)
}

pub fn ts3w_in_game_dir(game_dir: &Path) -> PathBuf {
    game_dir.join("Game").join("Bin").join("TS3W.exe")
}

pub fn inspect_game_dir(game_dir: Option<&Path>) -> GameInstallInfo {
    let Some(dir) = game_dir else {
        return GameInstallInfo {
            detected: false,
            game_dir: None,
            ts3w_path: None,
            ts3w_sha256: None,
            version_ok: false,
            simlink_asi_installed: false,
            asi_loader_installed: false,
            message: "The Sims 3 (1.67) install folder was not found automatically. Browse or enter your game folder in Game Setup or Settings.".to_string(),
        };
    };

    let ts3w = ts3w_in_game_dir(dir);
    if !ts3w.is_file() {
        return GameInstallInfo {
            detected: false,
            game_dir: Some(dir.display().to_string()),
            ts3w_path: None,
            ts3w_sha256: None,
            version_ok: false,
            simlink_asi_installed: false,
            asi_loader_installed: false,
            message: format!(
                "Could not find Game\\Bin\\TS3W.exe inside '{}'.",
                dir.display()
            ),
        };
    }

    let hash_res = sha256_file(&ts3w);
    let (ts3w_sha256, version_ok, hash_msg) = match hash_res {
        Ok(hash) => {
            let ok = constant_time_hex_eq(&hash, EXPECTED_TS3W_SHA256);
            let msg = if ok {
                "Verified The Sims 3 1.67 (Steam) executable.".to_string()
            } else {
                format!(
                    "Found TS3W.exe, but its SHA-256 ({}) does not match The Sims 3 1.67 Steam ({EXPECTED_TS3W_SHA256}).",
                    &hash[..12.min(hash.len())]
                )
            };
            (Some(hash), ok, msg)
        }
        Err(err) => (None, false, format!("Could not hash TS3W.exe: {err}")),
    };

    let game_bin = dir.join("Game").join("Bin");
    let simlink_asi_installed = game_bin.join("SimLink.asi").is_file();
    let asi_loader_installed = game_bin.join("wininet.dll").is_file();

    GameInstallInfo {
        detected: true,
        game_dir: Some(dir.display().to_string()),
        ts3w_path: Some(ts3w.display().to_string()),
        ts3w_sha256,
        version_ok,
        simlink_asi_installed,
        asi_loader_installed,
        message: hash_msg,
    }
}

pub fn resolve_profile_dir(configured: Option<&str>) -> Option<PathBuf> {
    if let Some(dir) = configured.map(str::trim).filter(|s| !s.is_empty()) {
        let p = PathBuf::from(dir);
        return p.is_dir().then_some(p);
    }

    if let Ok(explicit) = env::var("SIMSONLINE_TS3_DOCUMENTS") {
        let p = PathBuf::from(explicit.trim());
        if p.is_dir() {
            return Some(p);
        }
    }
    native_profile_dir()
}

pub fn native_profile_dir() -> Option<PathBuf> {
    #[cfg(windows)]
    {
        if let Some(raw_docs) = reg_query_value(
            r"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders",
            "Personal",
        )
        .or_else(|| {
            reg_query_value(
                r"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders",
                "Personal",
            )
        }) {
            let expanded = expand_windows_env_vars(&raw_docs);
            let p = PathBuf::from(expanded)
                .join("Electronic Arts")
                .join("The Sims 3");
            if p.is_dir() {
                return Some(p);
            }
        }
        if let Ok(home) = env::var("USERPROFILE") {
            let p = PathBuf::from(home)
                .join("Documents")
                .join("Electronic Arts")
                .join("The Sims 3");
            if p.is_dir() {
                return Some(p);
            }
        }
    }

    #[cfg(not(windows))]
    if let Ok(home) = env::var("HOME") {
        let p = PathBuf::from(home)
            .join("Documents")
            .join("Electronic Arts")
            .join("The Sims 3");
        if p.is_dir() {
            return Some(p);
        }
    }

    None
}

pub fn inspect_profile_dir(profile_dir: Option<&Path>, simlink_asi_installed: bool) -> ProfileInfo {
    let Some(dir) = profile_dir else {
        return ProfileInfo {
            detected: false,
            profile_dir: None,
            resource_cfg_installed: false,
            fork_package_installed: false,
            host_mod_installed: false,
            saves: Vec::new(),
            ready_to_play: false,
        };
    };

    let mods = dir.join("Mods");
    let packages = mods.join("Packages");
    let resource_cfg_installed = mods.join("Resource.cfg").is_file();
    let fork_package_installed = packages.join("SimsOnlineGameplay02Cold.package").is_file();
    let host_mod_installed = packages.join("SimsOnlineServerHostMod.package").is_file();
    let saves = list_saves(&dir.join("Saves"));

    let ready_to_play = simlink_asi_installed
        && resource_cfg_installed
        && fork_package_installed
        && host_mod_installed;

    ProfileInfo {
        detected: dir.is_dir(),
        profile_dir: Some(dir.display().to_string()),
        resource_cfg_installed,
        fork_package_installed,
        host_mod_installed,
        saves,
        ready_to_play,
    }
}

pub fn list_saves(saves_dir: &Path) -> Vec<String> {
    let Ok(entries) = fs::read_dir(saves_dir) else {
        return Vec::new();
    };
    let mut names = Vec::new();
    for entry in entries.filter_map(Result::ok) {
        if !entry.path().is_dir() {
            continue;
        }
        let name = entry.file_name().to_string_lossy().into_owned();
        let lower = name.to_ascii_lowercase();
        if lower.ends_with(".sims3") {
            names.push(name);
        } else if let Some(canonical) = lower.strip_suffix(".lastgood.old")
            .or_else(|| lower.strip_suffix(".lastgood"))
            .filter(|stem| stem.ends_with(".sims3"))
        {
            // The controller can restore this slot even when its canonical directory is missing.
            names.push(name[..canonical.len()].to_owned());
        }
    }
    names.sort_by_key(|s| s.to_ascii_lowercase());
    names.dedup_by(|a, b| a.eq_ignore_ascii_case(b));
    names
}

pub fn discover_runtime_tools(
    configured_runtime_dir: Option<&str>,
    data_dir: &Path,
    repo_root: Option<&Path>,
) -> RuntimeToolsInfo {
    let mut search_dirs: Vec<PathBuf> = Vec::new();
    if let Some(dir) = configured_runtime_dir.map(str::trim).filter(|s| !s.is_empty()) {
        search_dirs.push(PathBuf::from(dir));
    }
    search_dirs.push(data_dir.join("runtime"));
    search_dirs.push(data_dir.to_path_buf());
    if let Ok(exe) = env::current_exe() {
        if let Some(parent) = exe.parent() {
            search_dirs.push(parent.to_path_buf());
            search_dirs.push(parent.join("runtime"));
        }
    }
    if let Some(repo) = repo_root {
        search_dirs.push(repo.join("tools").join("tester_kit"));
        search_dirs.push(
            repo.join("DedicatedServer")
                .join("bin")
                .join("Debug")
                .join("net8.0"),
        );
        search_dirs.push(
            repo.join("DedicatedServer")
                .join("bin")
                .join("Release")
                .join("net8.0"),
        );
        search_dirs.push(
            repo.join("SimsOnline.Client")
                .join("bin")
                .join("Debug")
                .join("net8.0"),
        );
        search_dirs.push(
            repo.join("SimsOnline.Client")
                .join("bin")
                .join("Release")
                .join("net8.0"),
        );
    }

    let dedicated_server_exe = find_first_file(
        &search_dirs,
        &[
            "SimsOnline.DedicatedServer.exe",
            "server/SimsOnline.DedicatedServer.exe",
            "DedicatedServer-win-x64/SimsOnline.DedicatedServer.exe",
            "SimsOnline.DedicatedServer",
        ],
    );
    let client_exe = find_first_file(
        &search_dirs,
        &[
            "SimsOnline.Client.exe",
            "client/SimsOnline.Client.exe",
            "SimsOnline.Client-win-x64/SimsOnline.Client.exe",
            "SimsOnline.Client",
        ],
    );
    let build_fork_ps1 = find_first_file(&search_dirs, &["build-fork.ps1"]);
    let install_ps1 = find_first_file(&search_dirs, &["install.ps1"]);
    let uninstall_ps1 = find_first_file(&search_dirs, &["uninstall.ps1"]);

    let kit_dir = build_fork_ps1
        .as_deref()
        .and_then(Path::parent)
        .map(|p| p.display().to_string());

    let runtime_dir = configured_runtime_dir
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(ToString::to_string)
        .or_else(|| {
            client_exe
                .as_deref()
                .and_then(Path::parent)
                .map(|p| p.display().to_string())
        })
        .or_else(|| kit_dir.clone());

    let compiler_ready = build_fork_ps1.is_some() && install_ps1.is_some();
    let host_ready = dedicated_server_exe.is_some();
    let join_ready = client_exe.is_some();

    RuntimeToolsInfo {
        runtime_dir,
        dedicated_server_exe: dedicated_server_exe.map(|p| p.display().to_string()),
        client_exe: client_exe.map(|p| p.display().to_string()),
        build_fork_ps1: build_fork_ps1.map(|p| p.display().to_string()),
        install_ps1: install_ps1.map(|p| p.display().to_string()),
        uninstall_ps1: uninstall_ps1.map(|p| p.display().to_string()),
        kit_dir,
        compiler_ready,
        host_ready,
        join_ready,
    }
}

fn find_first_file(dirs: &[PathBuf], relative_names: &[&str]) -> Option<PathBuf> {
    for dir in dirs {
        for rel in relative_names {
            let cand = dir.join(rel);
            if cand.is_file() {
                return Some(cand);
            }
        }
    }
    None
}

/// Best-effort discovery of a checkout root (for kit scripts or dev binaries when running from source).
pub fn find_optional_repo_root() -> Option<PathBuf> {
    if let Ok(cwd) = env::current_dir() {
        if let Some(root) = walk_up_for_repo(&cwd) {
            return Some(root);
        }
    }
    if let Ok(exe) = env::current_exe() {
        if let Some(parent) = exe.parent() {
            if let Some(root) = walk_up_for_repo(parent) {
                return Some(root);
            }
        }
    }
    None
}

fn walk_up_for_repo(start: &Path) -> Option<PathBuf> {
    let mut cur = Some(start);
    while let Some(dir) = cur {
        if dir.join("SimsOnline.sln").is_file() {
            return Some(dir.to_path_buf());
        }
        cur = dir.parent();
    }
    None
}

#[cfg(windows)]
fn find_game_dir_from_registry() -> Option<PathBuf> {
    for key in [
        r"HKLM\SOFTWARE\WOW6432Node\Sims\The Sims 3",
        r"HKLM\SOFTWARE\Sims\The Sims 3",
    ] {
        if let Some(dir) = reg_query_value(key, "Install Dir") {
            let p = PathBuf::from(dir);
            if ts3w_in_game_dir(&p).is_file() {
                return Some(p);
            }
        }
    }
    if let Some(steam_dir) = reg_query_value(
        r"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 47890",
        "InstallLocation",
    ) {
        let p = PathBuf::from(steam_dir);
        if ts3w_in_game_dir(&p).is_file() {
            return Some(p);
        }
    }
    None
}

#[cfg(windows)]
fn reg_query_value(key: &str, value_name: &str) -> Option<String> {
    let out = Command::new("reg")
        .args(["query", key, "/v", value_name])
        .output()
        .ok()?;
    if !out.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&out.stdout);
    for line in text.lines() {
        let trimmed = line.trim();
        if !trimmed.starts_with(value_name) {
            continue;
        }
        if let Some((_, rhs)) = trimmed.split_once("REG_") {
            let parts: Vec<&str> = rhs.splitn(2, char::is_whitespace).collect();
            if parts.len() == 2 {
                let val = parts[1].trim();
                if !val.is_empty() {
                    return Some(val.to_string());
                }
            }
        }
    }
    None
}

#[cfg(windows)]
fn expand_windows_env_vars(input: &str) -> String {
    let mut out = String::new();
    let chars: Vec<char> = input.chars().collect();
    let mut i = 0;
    while i < chars.len() {
        if chars[i] == '%' {
            if let Some(end) = chars[i + 1..].iter().position(|&c| c == '%') {
                let var_name: String = chars[i + 1..i + 1 + end].iter().collect();
                if let Ok(val) = env::var(&var_name) {
                    out.push_str(&val);
                    i += end + 2;
                    continue;
                }
            }
        }
        out.push(chars[i]);
        i += 1;
    }
    out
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
            "sims3online_detect_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    #[test]
    fn discovers_both_controllers_in_an_extracted_release() {
        let data = temp_dir_for("release-layout");
        let runtime = data.join("runtime");
        let server = runtime.join("DedicatedServer-win-x64/SimsOnline.DedicatedServer.exe");
        let client = runtime.join("SimsOnline.Client-win-x64/SimsOnline.Client.exe");
        for path in [&server, &client] {
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, b"exe").unwrap();
        }
        let tools = discover_runtime_tools(None, &data, None);
        assert_eq!(tools.dedicated_server_exe.as_deref().map(Path::new), Some(server.as_path()));
        assert_eq!(tools.client_exe.as_deref().map(Path::new), Some(client.as_path()));
        fs::remove_dir_all(data).unwrap();
    }

    #[test]
    fn roster_lists_save_directories_and_recoverable_slots_once() {
        let root = temp_dir_for("save-roster");
        fs::create_dir_all(root.join("Player.sims3")).unwrap();
        fs::create_dir_all(root.join("Player.sims3.lastgood")).unwrap();
        fs::create_dir_all(root.join("Recovered.sims3.lastgood")).unwrap();
        fs::create_dir_all(root.join("Window2.sims3.lastgood.old")).unwrap();
        fs::create_dir_all(root.join("Ignore.sims3.backup")).unwrap();
        fs::write(root.join("File.sims3"), b"not a save folder").unwrap();
        assert_eq!(list_saves(&root), ["Player.sims3", "Recovered.sims3", "Window2.sims3"]);
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn explicit_game_picker_paths_resolve_only_the_selected_installation() {
        let root = temp_dir_for("game-picker");
        let bin = root.join("Game").join("Bin");
        fs::create_dir_all(&bin).unwrap();
        let exe = bin.join("TS3W.exe");
        fs::write(&exe, b"fixture").unwrap();
        for path in [&root, &bin, &exe] {
            assert_eq!(resolve_game_dir(path.to_str()), Some(root.clone()));
        }
        let missing = root.join("unavailable");
        assert!(resolve_game_dir(missing.to_str()).is_none());
        assert!(resolve_profile_dir(missing.to_str()).is_none());
        fs::remove_dir_all(root).unwrap();
    }

    #[test]
    fn detects_profile_saves_clean_room_outputs_and_runtime_tools_in_temp_dir() {
        let root = temp_dir_for("all");
        let game = root.join("GameRoot");
        let game_bin = game.join("Game").join("Bin");
        fs::create_dir_all(&game_bin).unwrap();
        fs::write(game_bin.join("TS3W.exe"), b"fake-ts3").unwrap();
        fs::write(game_bin.join("SimLink.asi"), b"asi").unwrap();
        fs::write(game_bin.join("wininet.dll"), b"loader").unwrap();

        let game_info = inspect_game_dir(Some(&game));
        assert!(game_info.detected);
        assert!(!game_info.version_ok); // fake TS3W.exe does not match 1.67 Steam hash
        assert!(game_info.simlink_asi_installed);
        assert!(game_info.asi_loader_installed);

        let profile = root.join("Profile");
        fs::create_dir_all(profile.join("Mods").join("Packages")).unwrap();
        fs::create_dir_all(profile.join("Saves").join("Sunset Valley.sims3")).unwrap();
        fs::create_dir_all(profile.join("Saves").join("Sunset Valley.sims3.backup")).unwrap();
        fs::write(profile.join("Mods").join("Resource.cfg"), b"Priority 500").unwrap();
        fs::write(
            profile
                .join("Mods")
                .join("Packages")
                .join("SimsOnlineGameplay02Cold.package"),
            b"DBPF",
        )
        .unwrap();
        fs::write(
            profile
                .join("Mods")
                .join("Packages")
                .join("SimsOnlineServerHostMod.package"),
            b"DBPF",
        )
        .unwrap();

        let profile_info = inspect_profile_dir(Some(&profile), game_info.simlink_asi_installed);
        assert!(profile_info.detected);
        assert!(profile_info.ready_to_play);
        assert_eq!(profile_info.saves, vec!["Sunset Valley.sims3".to_string()]);

        let runtime = root.join("Runtime");
        fs::create_dir_all(runtime.join("client")).unwrap();
        fs::write(runtime.join("SimsOnline.DedicatedServer.exe"), b"srv").unwrap();
        fs::write(runtime.join("client").join("SimsOnline.Client.exe"), b"cli").unwrap();
        fs::write(runtime.join("install.ps1"), b"").unwrap();
        fs::write(runtime.join("build-fork.ps1"), b"").unwrap();
        fs::write(runtime.join("uninstall.ps1"), b"").unwrap();

        let runtime_str = runtime.display().to_string();
        let tools = discover_runtime_tools(Some(&runtime_str), &root.join("Data"), None);
        assert!(tools.compiler_ready);
        assert!(tools.host_ready);
        assert!(tools.join_ready);

        let _ = fs::remove_dir_all(&root);
    }
}

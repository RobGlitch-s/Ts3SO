#![forbid(unsafe_code)]

use std::cmp::Ordering;
use std::env;
use std::fs;
use std::io::{Read, Write};
use std::net::TcpStream;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

#[cfg(windows)]
use crate::config::find_pwsh_or_powershell;
use crate::config::{find_executable, LauncherConfig, UpdateChannel};
use crate::json::{parse_json, JsonObj, JsonValue};
use crate::sha256::{constant_time_hex_eq, sha256_file};

pub const APP_VERSION: &str = env!("CARGO_PKG_VERSION");

pub const ALLOWED_GITHUB_HOSTS: [&str; 4] = [
    "api.github.com",
    "github.com",
    "objects.githubusercontent.com",
    "release-assets.githubusercontent.com",
];

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SemVer {
    pub major: u64,
    pub minor: u64,
    pub patch: u64,
    pub pre: Vec<String>,
}

impl SemVer {
    pub fn parse(raw: &str) -> Result<Self, String> {
        let trimmed = raw.trim();
        let no_v = trimmed
            .strip_prefix('v')
            .or_else(|| trimmed.strip_prefix('V'))
            .unwrap_or(trimmed);
        let no_build = no_v.split('+').next().unwrap_or(no_v);
        let (core, pre_str) = match no_build.split_once('-') {
            Some((c, p)) => (c, Some(p)),
            None => (no_build, None),
        };
        let parts: Vec<&str> = core.split('.').collect();
        if parts.len() != 3 {
            return Err(format!("invalid semver '{raw}'"));
        }
        let major = parts[0]
            .parse::<u64>()
            .map_err(|_| format!("invalid semver major '{raw}'"))?;
        let minor = parts[1]
            .parse::<u64>()
            .map_err(|_| format!("invalid semver minor '{raw}'"))?;
        let patch = parts[2]
            .parse::<u64>()
            .map_err(|_| format!("invalid semver patch '{raw}'"))?;
        let pre = match pre_str {
            Some(p) if !p.is_empty() => p.split('.').map(ToString::to_string).collect(),
            Some(_) => return Err(format!("empty prerelease in semver '{raw}'")),
            None => Vec::new(),
        };
        Ok(Self {
            major,
            minor,
            patch,
            pre,
        })
    }

    pub fn is_prerelease(&self) -> bool {
        !self.pre.is_empty()
    }
}

impl Ord for SemVer {
    fn cmp(&self, other: &Self) -> Ordering {
        match (self.major, self.minor, self.patch).cmp(&(other.major, other.minor, other.patch)) {
            Ordering::Equal => {}
            non_eq => return non_eq,
        }
        match (self.pre.is_empty(), other.pre.is_empty()) {
            (true, true) => Ordering::Equal,
            (true, false) => Ordering::Greater,
            (false, true) => Ordering::Less,
            (false, false) => {
                for (a, b) in self.pre.iter().zip(other.pre.iter()) {
                    let ord = match (a.parse::<u64>(), b.parse::<u64>()) {
                        (Ok(na), Ok(nb)) => na.cmp(&nb),
                        (Ok(_), Err(_)) => Ordering::Less,
                        (Err(_), Ok(_)) => Ordering::Greater,
                        (Err(_), Err(_)) => a.cmp(b),
                    };
                    if ord != Ordering::Equal {
                        return ord;
                    }
                }
                self.pre.len().cmp(&other.pre.len())
            }
        }
    }
}

impl PartialOrd for SemVer {
    fn partial_cmp(&self, other: &Self) -> Option<Ordering> {
        Some(self.cmp(other))
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReleaseAsset {
    pub name: String,
    pub download_url: String,
    pub size: u64,
}

impl ReleaseAsset {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("name", self.name.as_str())
            .insert("download_url", self.download_url.as_str())
            .insert("size", self.size)
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ReleaseInfo {
    pub tag_name: String,
    pub version: String,
    pub name: String,
    pub body: String,
    pub published_at: String,
    pub prerelease: bool,
    pub draft: bool,
    pub html_url: String,
    pub assets: Vec<ReleaseAsset>,
}

impl ReleaseInfo {
    pub fn is_beta(&self) -> bool {
        self.prerelease
            || SemVer::parse(&self.tag_name)
                .map(|v| v.is_prerelease())
                .unwrap_or(false)
    }

    pub fn channel(&self) -> UpdateChannel {
        if self.is_beta() {
            UpdateChannel::Beta
        } else {
            UpdateChannel::Stable
        }
    }

    pub fn to_json(&self) -> JsonValue {
        let assets = self.assets.iter().map(ReleaseAsset::to_json).collect();
        JsonObj::new()
            .insert("tag_name", self.tag_name.as_str())
            .insert("version", self.version.as_str())
            .insert("name", self.name.as_str())
            .insert("body", self.body.as_str())
            .insert("published_at", self.published_at.as_str())
            .insert("prerelease", self.prerelease)
            .insert("channel", self.channel().as_str())
            .insert("html_url", self.html_url.as_str())
            .insert("assets", JsonValue::Array(assets))
            .build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdateCheckResult {
    pub current_version: String,
    pub channel: UpdateChannel,
    pub repo: String,
    pub update_available: bool,
    pub latest: Option<ReleaseInfo>,
    pub releases: Vec<ReleaseInfo>,
    pub message: String,
}

impl UpdateCheckResult {
    pub fn to_json(&self) -> JsonValue {
        let releases = self.releases.iter().map(ReleaseInfo::to_json).collect();
        let mut obj = JsonObj::new()
            .insert("current_version", self.current_version.as_str())
            .insert("channel", self.channel.as_str())
            .insert("repo", self.repo.as_str())
            .insert("update_available", self.update_available)
            .insert("releases", JsonValue::Array(releases))
            .insert("message", self.message.as_str());
        obj = match &self.latest {
            Some(rel) => obj.insert("latest", rel.to_json()),
            None => obj.insert("latest", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AppliedUpdate {
    pub version: String,
    pub asset_name: String,
    pub sha256: String,
    pub staged_dir: String,
    pub runtime_dir: String,
    pub self_update_script: Option<String>,
}

impl AppliedUpdate {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("version", self.version.as_str())
            .insert("asset_name", self.asset_name.as_str())
            .insert("sha256", self.sha256.as_str())
            .insert("staged_dir", self.staged_dir.as_str())
            .insert("runtime_dir", self.runtime_dir.as_str())
            .insert_opt_str("self_update_script", self.self_update_script.as_deref())
            .build()
    }
}

/// Abstract HTTP transport so GitHub HTTPS queries can be swapped for loopback mock tests.
pub trait HttpTransport {
    fn get_bytes(&self, url: &str) -> Result<Vec<u8>, String>;
    fn download_file(&self, url: &str, dest: &Path) -> Result<(), String>;
}

#[derive(Debug, Default, Clone, Copy)]
pub struct SystemHttpTransport;

impl HttpTransport for SystemHttpTransport {
    fn get_bytes(&self, url: &str) -> Result<Vec<u8>, String> {
        if is_loopback_http(url) {
            return loopback_http_get(url);
        }
        fetch_https_bytes(url)
    }

    fn download_file(&self, url: &str, dest: &Path) -> Result<(), String> {
        if is_loopback_http(url) {
            let bytes = loopback_http_get(url)?;
            if let Some(parent) = dest.parent() {
                fs::create_dir_all(parent)
                    .map_err(|e| format!("failed creating dir '{}': {e}", parent.display()))?;
            }
            fs::write(dest, &bytes)
                .map_err(|e| format!("failed writing '{}': {e}", dest.display()))?;
            return Ok(());
        }
        download_https_file(url, dest)
    }
}

/// Validates that a URL is HTTPS on an allowlisted GitHub host (or loopback HTTP only when an explicit override is enabled).
pub fn validate_release_url(url: &str, allow_loopback_http: bool) -> Result<(), String> {
    let trimmed = url.trim();
    if trimmed.is_empty() || trimmed.bytes().any(|b| b.is_ascii_control() || b == b' ') {
        return Err("invalid URL: empty or contains whitespace/control characters".to_string());
    }

    let (scheme, rest) = trimmed
        .split_once("://")
        .ok_or_else(|| format!("invalid URL '{trimmed}': missing scheme"))?;
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    if authority.contains('@') {
        return Err("refusing URL with embedded credentials".to_string());
    }

    let host = extract_host(authority)?;
    let lower_host = host.to_ascii_lowercase();

    if scheme.eq_ignore_ascii_case("http") {
        if allow_loopback_http && is_loopback_host(&lower_host) {
            return Ok(());
        }
        return Err(format!(
            "refusing insecure HTTP URL '{trimmed}': HTTPS is required"
        ));
    }

    if !scheme.eq_ignore_ascii_case("https") {
        return Err(format!(
            "refusing unsupported URL scheme '{scheme}': HTTPS is required"
        ));
    }

    if !ALLOWED_GITHUB_HOSTS
        .iter()
        .any(|allowed| *allowed == lower_host)
    {
        return Err(format!(
            "refusing download host '{host}': only GitHub release hosts are permitted"
        ));
    }

    Ok(())
}

fn extract_host(authority: &str) -> Result<&str, String> {
    if authority.is_empty() {
        return Err("URL missing host".to_string());
    }
    if let Some(after_open) = authority.strip_prefix('[') {
        let end = after_open
            .find(']')
            .ok_or_else(|| "invalid IPv6 host in URL".to_string())?;
        return Ok(&after_open[..end]);
    }
    Ok(authority.split(':').next().unwrap_or(authority))
}

fn is_loopback_host(lower_host: &str) -> bool {
    matches!(lower_host, "127.0.0.1" | "::1" | "localhost")
}

fn is_loopback_http(url: &str) -> bool {
    let Some(rest) = url.strip_prefix("http://") else {
        return false;
    };
    let authority = rest.split(['/', '?', '#']).next().unwrap_or("");
    extract_host(authority)
        .map(|h| is_loopback_host(&h.to_ascii_lowercase()))
        .unwrap_or(false)
}

pub fn check_for_updates(
    cfg: &LauncherConfig,
    channel_override: Option<UpdateChannel>,
    releases_url_override: Option<&str>,
    transport: &dyn HttpTransport,
) -> Result<UpdateCheckResult, String> {
    let channel = channel_override.unwrap_or(cfg.update_channel);
    let allow_loopback = releases_url_override.is_some();
    let api_url = match releases_url_override {
        Some(u) => u.trim().to_string(),
        None => format!(
            "https://api.github.com/repos/{}/releases?per_page=100",
            cfg.release_repo
        ),
    };
    validate_release_url(&api_url, allow_loopback)?;

    let raw_bytes = transport.get_bytes(&api_url)?;
    let raw_text = String::from_utf8(raw_bytes)
        .map_err(|e| format!("GitHub releases response was not valid UTF-8: {e}"))?;
    let json = parse_json(&raw_text)
        .map_err(|e| format!("failed parsing GitHub releases JSON: {e}"))?;
    let all_releases = parse_github_releases(&json)?;

    let mut matching: Vec<ReleaseInfo> = all_releases
        .into_iter()
        .filter(|r| !r.draft)
        .filter(|r| match channel {
            UpdateChannel::Stable => !r.is_beta(),
            UpdateChannel::Beta => true,
        })
        .collect();

    matching.sort_by(|a, b| {
        let va = SemVer::parse(&a.tag_name);
        let vb = SemVer::parse(&b.tag_name);
        match (va, vb) {
            (Ok(sa), Ok(sb)) => sb.cmp(&sa),
            (Ok(_), Err(_)) => Ordering::Less,
            (Err(_), Ok(_)) => Ordering::Greater,
            (Err(_), Err(_)) => b.tag_name.cmp(&a.tag_name),
        }
    });

    let current = SemVer::parse(APP_VERSION).ok();
    let latest = matching.first().cloned();
    let update_available = match (&current, &latest) {
        (Some(cur), Some(lat)) => SemVer::parse(&lat.tag_name)
            .map(|lat_v| lat_v > *cur)
            .unwrap_or(false),
        _ => false,
    };

    let message = if matching.is_empty() {
        format!("No {} releases published yet for {}.", channel.as_str(), cfg.release_repo)
    } else if update_available {
        format!(
            "Update available: {} (current v{APP_VERSION})",
            latest.as_ref().map(|r| r.tag_name.as_str()).unwrap_or("")
        )
    } else {
        format!("You are up to date (v{APP_VERSION}, {} channel).", channel.as_str())
    };

    Ok(UpdateCheckResult {
        current_version: APP_VERSION.to_string(),
        channel,
        repo: cfg.release_repo.clone(),
        update_available,
        latest,
        releases: matching,
        message,
    })
}

pub fn parse_github_releases(val: &JsonValue) -> Result<Vec<ReleaseInfo>, String> {
    let arr = val
        .as_array()
        .ok_or_else(|| "GitHub releases payload must be a JSON array".to_string())?;
    let mut out = Vec::with_capacity(arr.len());
    for item in arr {
        let tag_name = item
            .get("tag_name")
            .and_then(JsonValue::as_str)
            .unwrap_or("")
            .trim()
            .to_string();
        if tag_name.is_empty() {
            continue;
        }
        let version = tag_name
            .strip_prefix('v')
            .or_else(|| tag_name.strip_prefix('V'))
            .unwrap_or(&tag_name)
            .to_string();
        let name = item
            .get("name")
            .and_then(JsonValue::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .unwrap_or(&tag_name)
            .to_string();
        let body = item
            .get("body")
            .and_then(JsonValue::as_str)
            .unwrap_or("")
            .to_string();
        let published_at = item
            .get("published_at")
            .and_then(JsonValue::as_str)
            .unwrap_or("")
            .to_string();
        let prerelease = item
            .get("prerelease")
            .and_then(JsonValue::as_bool)
            .unwrap_or(false);
        let draft = item
            .get("draft")
            .and_then(JsonValue::as_bool)
            .unwrap_or(false);
        let html_url = item
            .get("html_url")
            .and_then(JsonValue::as_str)
            .unwrap_or("")
            .to_string();

        let mut assets = Vec::new();
        if let Some(raw_assets) = item.get("assets").and_then(JsonValue::as_array) {
            for a in raw_assets {
                let aname = a
                    .get("name")
                    .and_then(JsonValue::as_str)
                    .unwrap_or("")
                    .trim()
                    .to_string();
                let url = a
                    .get("browser_download_url")
                    .and_then(JsonValue::as_str)
                    .unwrap_or("")
                    .trim()
                    .to_string();
                let size = a.get("size").and_then(JsonValue::as_u64).unwrap_or(0);
                if !aname.is_empty() && !url.is_empty() {
                    assets.push(ReleaseAsset {
                        name: aname,
                        download_url: url,
                        size,
                    });
                }
            }
        }

        out.push(ReleaseInfo {
            tag_name,
            version,
            name,
            body,
            published_at,
            prerelease,
            draft,
            html_url,
            assets,
        });
    }
    Ok(out)
}

/// Downloads, SHA-256 verifies (fail-closed!), unpacks, and stages an update release.
pub fn apply_update(
    cfg: &LauncherConfig,
    data_dir: &Path,
    channel_override: Option<UpdateChannel>,
    target_version: Option<&str>,
    releases_url_override: Option<&str>,
    transport: &dyn HttpTransport,
) -> Result<AppliedUpdate, String> {
    let check = check_for_updates(cfg, channel_override, releases_url_override, transport)?;
    if check.releases.is_empty() {
        return Err(check.message);
    }

    let release = match target_version.map(str::trim).filter(|s| !s.is_empty()) {
        Some(tag) => {
            let norm = tag.strip_prefix('v').unwrap_or(tag);
            check
                .releases
                .iter()
                .find(|r| r.tag_name == tag || r.version == norm)
                .cloned()
                .ok_or_else(|| format!("release '{tag}' not found in {} channel", check.channel.as_str()))?
        }
        None => check
            .latest
            .ok_or_else(|| "no matching release found".to_string())?,
    };

    let archive_asset = select_archive_asset(&release.assets).ok_or_else(|| {
        format!(
            "release '{}' has no downloadable player runtime archive",
            release.tag_name
        )
    })?;
    validate_safe_filename(&archive_asset.name)?;
    let allow_loopback = releases_url_override.is_some();
    validate_release_url(&archive_asset.download_url, allow_loopback)?;

    let expected_sha256 =
        fetch_expected_sha256(&release.assets, &archive_asset.name, allow_loopback, transport)?;

    let updates_root = data_dir.join("updates").join(sanitize_version_dir(&release.version));
    let download_path = updates_root.join(&archive_asset.name);
    let staged_dir = updates_root.join("staged");
    if staged_dir.exists() {
        let _ = fs::remove_dir_all(&staged_dir);
    }
    fs::create_dir_all(&staged_dir)
        .map_err(|e| format!("failed creating staged update dir: {e}"))?;

    transport.download_file(&archive_asset.download_url, &download_path)?;

    let actual_sha256 = sha256_file(&download_path)?;
    if !constant_time_hex_eq(&actual_sha256, &expected_sha256) {
        let _ = fs::remove_file(&download_path);
        let _ = fs::remove_dir_all(&staged_dir);
        return Err(format!(
            "SHA-256 verification failed for '{}': expected {expected_sha256}, got {actual_sha256}. Refusing to extract unverified archive.",
            archive_asset.name
        ));
    }

    extract_archive(&download_path, &staged_dir)?;

    let runtime_dir = cfg
        .runtime_dir
        .as_deref()
        .map(PathBuf::from)
        .unwrap_or_else(|| data_dir.join("runtime"));
    let self_update_script = install_staged_files(&staged_dir, &runtime_dir, data_dir)?;

    Ok(AppliedUpdate {
        version: release.tag_name,
        asset_name: archive_asset.name.clone(),
        sha256: actual_sha256,
        staged_dir: staged_dir.display().to_string(),
        runtime_dir: runtime_dir.display().to_string(),
        self_update_script: self_update_script.map(|p| p.display().to_string()),
    })
}

fn select_archive_asset(assets: &[ReleaseAsset]) -> Option<&ReleaseAsset> {
    let mut candidates: Vec<&ReleaseAsset> = assets
        .iter()
        .filter(|a| {
            let lower = a.name.to_ascii_lowercase();
            // The tagged release also includes two standalone server builds.
            (lower.ends_with(".zip") || lower.ends_with(".tar.gz") || lower.ends_with(".tgz"))
                && !lower.starts_with("simlink_headless_server-")
                && !lower.starts_with("simsonline-linux-x64-")
                && !lower.starts_with("sims3online-linux-x64-")
        })
        .collect();
    if candidates.is_empty() {
        return None;
    }
    candidates.sort_by_key(|a| {
        let lower = a.name.to_ascii_lowercase();
        let player_bundle = lower.starts_with("simsonline-win-x64-")
            || lower.starts_with("sims3online-win-x64-");
        let win_score = if lower.contains("win") { 0 } else { 1 };
        let zip_score = if lower.ends_with(".zip") { 0 } else { 1 };
        (!player_bundle, win_score, zip_score, lower)
    });
    candidates.into_iter().next()
}

fn fetch_expected_sha256(
    assets: &[ReleaseAsset],
    archive_name: &str,
    allow_loopback: bool,
    transport: &dyn HttpTransport,
) -> Result<String, String> {
    let per_asset_name = format!("{archive_name}.sha256");
    if let Some(asset) = assets
        .iter()
        .find(|a| a.name.eq_ignore_ascii_case(&per_asset_name))
    {
        validate_release_url(&asset.download_url, allow_loopback)?;
        let bytes = transport.get_bytes(&asset.download_url)?;
        let text = String::from_utf8(bytes)
            .map_err(|_| format!("checksum file '{}' is not valid UTF-8", asset.name))?;
        if let Some(hash) = parse_sha256_manifest(&text, archive_name) {
            return Ok(hash);
        }
        return Err(format!(
            "checksum file '{}' did not contain a valid SHA-256 for '{archive_name}'",
            asset.name
        ));
    }

    if let Some(sums) = assets.iter().find(|a| {
        a.name.eq_ignore_ascii_case("SHA256SUMS.txt")
            || a.name.eq_ignore_ascii_case("SHA256SUMS")
    }) {
        validate_release_url(&sums.download_url, allow_loopback)?;
        let bytes = transport.get_bytes(&sums.download_url)?;
        let text = String::from_utf8(bytes)
            .map_err(|_| format!("checksum file '{}' is not valid UTF-8", sums.name))?;
        if let Some(hash) = parse_sha256_manifest(&text, archive_name) {
            return Ok(hash);
        }
        return Err(format!(
            "'{}' did not list a SHA-256 checksum for '{archive_name}'",
            sums.name
        ));
    }

    Err(format!(
        "refusing unverified update: release provides neither '{per_asset_name}' nor 'SHA256SUMS.txt'"
    ))
}

pub fn parse_sha256_manifest(text: &str, target_file: &str) -> Option<String> {
    let lines: Vec<&str> = text
        .lines()
        .map(str::trim)
        .filter(|l| !l.is_empty() && !l.starts_with('#'))
        .collect();

    // Single-line bare digest in `<asset>.sha256`
    if lines.len() == 1 {
        let tokens: Vec<&str> = lines[0].split_whitespace().collect();
        if tokens.len() == 1 && is_hex64(tokens[0]) {
            return Some(tokens[0].to_ascii_lowercase());
        }
    }

    for line in lines {
        let mut parts = line.split_whitespace();
        let Some(hash) = parts.next() else {
            continue;
        };
        if !is_hex64(hash) {
            continue;
        }
        let Some(rest) = parts.next() else {
            continue;
        };
        let fname = rest.trim_start_matches('*');
        let base = Path::new(fname)
            .file_name()
            .and_then(|s| s.to_str())
            .unwrap_or(fname);
        if base == target_file {
            return Some(hash.to_ascii_lowercase());
        }
    }
    None
}

fn is_hex64(s: &str) -> bool {
    s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit())
}

fn validate_safe_filename(name: &str) -> Result<(), String> {
    if name.is_empty()
        || name.contains("..")
        || name.contains('/')
        || name.contains('\\')
        || name.contains('\0')
    {
        return Err(format!("unsafe asset filename '{name}'"));
    }
    Ok(())
}

fn sanitize_version_dir(version: &str) -> String {
    version
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || matches!(c, '.' | '-' | '_') {
                c
            } else {
                '_'
            }
        })
        .collect()
}

fn extract_archive(archive_path: &Path, dest_dir: &Path) -> Result<(), String> {
    let lower = archive_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();

    if lower.ends_with(".tar.gz") || lower.ends_with(".tgz") {
        let tar = find_executable("tar").ok_or_else(|| {
            "system 'tar' executable not found to unpack .tar.gz release archive".to_string()
        })?;
        let out = Command::new(tar)
            .arg("-xzf")
            .arg(archive_path)
            .arg("-C")
            .arg(dest_dir)
            .output()
            .map_err(|e| format!("failed running tar: {e}"))?;
        if !out.status.success() {
            return Err(format!(
                "tar extraction failed: {}",
                String::from_utf8_lossy(&out.stderr).trim()
            ));
        }
        return Ok(());
    }

    if lower.ends_with(".zip") {
        #[cfg(windows)]
        {
            if let Some(ps) = find_pwsh_or_powershell() {
                let script = format!(
                    "Expand-Archive -LiteralPath '{}' -DestinationPath '{}' -Force",
                    archive_path.display().to_string().replace('\'', "''"),
                    dest_dir.display().to_string().replace('\'', "''"),
                );
                let out = Command::new(ps)
                    .args(["-NoProfile", "-NonInteractive", "-Command", &script])
                    .output()
                    .map_err(|e| format!("failed running PowerShell Expand-Archive: {e}"))?;
                if out.status.success() {
                    return Ok(());
                }
            }
        }
        #[cfg(not(windows))]
        if let Some(unzip) = find_executable("unzip") {
            let out = Command::new(unzip)
                .arg("-oq")
                .arg(archive_path)
                .arg("-d")
                .arg(dest_dir)
                .output()
                .map_err(|e| format!("failed running unzip: {e}"))?;
            if !out.status.success() {
                return Err(format!("unzip extraction failed: {}", String::from_utf8_lossy(&out.stderr).trim()));
            }
            return Ok(());
        }
        // BSD tar can also extract ZIP archives.
        if let Some(tar) = find_executable("tar") {
            let out = Command::new(tar)
                .arg("-xf")
                .arg(archive_path)
                .arg("-C")
                .arg(dest_dir)
                .output()
                .map_err(|e| format!("failed running tar on zip: {e}"))?;
            if out.status.success() {
                return Ok(());
            }
        }
        let extractor = if cfg!(windows) { "Expand-Archive" } else { "unzip" };
        return Err(format!("failed extracting .zip archive with {extractor} or a ZIP-capable tar"));
    }

    Err(format!(
        "unsupported archive format '{}'",
        archive_path.display()
    ))
}

fn install_staged_files(
    staged_dir: &Path,
    runtime_dir: &Path,
    data_dir: &Path,
) -> Result<Option<PathBuf>, String> {
    fs::create_dir_all(runtime_dir)
        .map_err(|e| format!("failed creating runtime dir '{}': {e}", runtime_dir.display()))?;

    let mut staged_launcher: Option<PathBuf> = None;
    copy_dir_recursive(staged_dir, runtime_dir, &mut staged_launcher)?;

    if let Some(new_exe) = staged_launcher {
        if let Ok(current_exe) = env::current_exe() {
            let script_path = data_dir.join("updates").join("update-launcher.cmd");
            let script = format!(
                "@echo off\r\ntimeout /t 1 /nobreak >nul\r\ncopy /Y \"{}\" \"{}\"\r\nstart \"\" \"{}\"\r\n",
                new_exe.display(),
                current_exe.display(),
                current_exe.display()
            );
            let _ = fs::write(&script_path, script);
            return Ok(Some(script_path));
        }
    }
    Ok(None)
}

fn copy_dir_recursive(
    src: &Path,
    dst: &Path,
    staged_launcher: &mut Option<PathBuf>,
) -> Result<(), String> {
    fs::create_dir_all(dst)
        .map_err(|e| format!("failed creating dir '{}': {e}", dst.display()))?;
    let entries = fs::read_dir(src)
        .map_err(|e| format!("failed reading dir '{}': {e}", src.display()))?;
    for entry in entries.filter_map(Result::ok) {
        let path = entry.path();
        let name = entry.file_name();
        let name_str = name.to_string_lossy();
        if path.is_dir() {
            copy_dir_recursive(&path, &dst.join(&name), staged_launcher)?;
        } else if name_str.eq_ignore_ascii_case("sims3online_launcher.exe") {
            let staged_bin = dst.join("sims3online_launcher.exe.new");
            fs::copy(&path, &staged_bin)
                .map_err(|e| format!("failed staging launcher binary: {e}"))?;
            *staged_launcher = Some(staged_bin);
        } else {
            fs::copy(&path, dst.join(&name))
                .map_err(|e| format!("failed copying '{}': {e}", path.display()))?;
        }
    }
    Ok(())
}

fn fetch_https_bytes(url: &str) -> Result<Vec<u8>, String> {
    if let Some(curl) = find_executable("curl.exe").or_else(|| find_executable("curl")) {
        let out = Command::new(curl)
            .args([
                "-fsSL",
                "--proto",
                "=https",
                "-A",
                "Sims3OnlineLauncher/1.0",
                "-H",
                "Accept: application/vnd.github+json",
                url,
            ])
            .output()
            .map_err(|e| format!("failed invoking curl: {e}"))?;
        if out.status.success() {
            return Ok(out.stdout);
        }
        let stderr = String::from_utf8_lossy(&out.stderr);
        return Err(format!("GitHub request failed: {}", stderr.trim()));
    }

    #[cfg(windows)]
    if let Some(ps) = find_pwsh_or_powershell() {
        let escaped = url.replace('\'', "''");
        let cmd = format!(
            "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; \
             (Invoke-WebRequest -UseBasicParsing -Uri '{escaped}' -Headers @{{'User-Agent'='Sims3OnlineLauncher/1.0';'Accept'='application/vnd.github+json'}}).Content"
        );
        let out = Command::new(ps)
            .args(["-NoProfile", "-NonInteractive", "-Command", &cmd])
            .output()
            .map_err(|e| format!("failed invoking PowerShell Invoke-WebRequest: {e}"))?;
        if out.status.success() {
            return Ok(out.stdout);
        }
        return Err(format!(
            "GitHub request failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }

    Err("neither curl nor PowerShell was found to query GitHub Releases".to_string())
}

fn download_https_file(url: &str, dest: &Path) -> Result<(), String> {
    if let Some(parent) = dest.parent() {
        fs::create_dir_all(parent)
            .map_err(|e| format!("failed creating dir '{}': {e}", parent.display()))?;
    }
    if let Some(curl) = find_executable("curl.exe").or_else(|| find_executable("curl")) {
        let out = Command::new(curl)
            .args([
                "-fsSL",
                "--proto",
                "=https",
                "-A",
                "Sims3OnlineLauncher/1.0",
                "-o",
            ])
            .arg(dest)
            .arg(url)
            .output()
            .map_err(|e| format!("failed invoking curl download: {e}"))?;
        if out.status.success() {
            return Ok(());
        }
        return Err(format!(
            "download failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }

    #[cfg(windows)]
    if let Some(ps) = find_pwsh_or_powershell() {
        let u = url.replace('\'', "''");
        let d = dest.display().to_string().replace('\'', "''");
        let cmd = format!(
            "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; \
             Invoke-WebRequest -UseBasicParsing -Uri '{u}' -OutFile '{d}'"
        );
        let out = Command::new(ps)
            .args(["-NoProfile", "-NonInteractive", "-Command", &cmd])
            .output()
            .map_err(|e| format!("failed invoking PowerShell download: {e}"))?;
        if out.status.success() {
            return Ok(());
        }
        return Err(format!(
            "download failed: {}",
            String::from_utf8_lossy(&out.stderr).trim()
        ));
    }

    Err("neither curl nor PowerShell was found to download release asset".to_string())
}

/// Pure-std HTTP/1.1 GET over loopback TCP (used strictly for local test override URLs).
fn loopback_http_get(url: &str) -> Result<Vec<u8>, String> {
    let rest = url
        .strip_prefix("http://")
        .ok_or_else(|| "loopback GET requires http://".to_string())?;
    let (authority, path_part) = match rest.find('/') {
        Some(idx) => (&rest[..idx], &rest[idx..]),
        None => (rest, "/"),
    };
    let mut stream = TcpStream::connect(authority)
        .map_err(|e| format!("failed connecting to loopback test server '{authority}': {e}"))?;
    let _ = stream.set_read_timeout(Some(Duration::from_secs(10)));
    let _ = stream.set_write_timeout(Some(Duration::from_secs(10)));
    let req = format!(
        "GET {path_part} HTTP/1.1\r\nHost: {authority}\r\nConnection: close\r\nUser-Agent: Sims3OnlineLauncher/1.0\r\n\r\n"
    );
    stream
        .write_all(req.as_bytes())
        .and_then(|()| stream.flush())
        .map_err(|e| format!("failed writing HTTP request: {e}"))?;

    let mut raw = Vec::new();
    stream
        .read_to_end(&mut raw)
        .map_err(|e| format!("failed reading HTTP response: {e}"))?;
    let split_pos = raw
        .windows(4)
        .position(|w| w == b"\r\n\r\n")
        .ok_or_else(|| "malformed HTTP response from loopback server".to_string())?;
    let head = String::from_utf8_lossy(&raw[..split_pos]);
    let status = head
        .lines()
        .next()
        .and_then(|l| l.split_whitespace().nth(1))
        .and_then(|s| s.parse::<u16>().ok())
        .unwrap_or(0);
    if !(200..300).contains(&status) {
        return Err(format!("HTTP {status} from '{url}'"));
    }
    Ok(raw[split_pos + 4..].to_vec())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::sha256::sha256_hex;
    use std::collections::HashMap;
    use std::net::TcpListener;
    use std::sync::{Arc, Mutex};
    use std::thread;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn temp_dir_for(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "sims3online_updater_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    /// Minimal pure-Rust stored-mode ZIP builder for self-contained update tests.
    fn make_stored_zip(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut out = Vec::new();
        let mut central = Vec::new();
        for (name, data) in entries {
            let offset = out.len() as u32;
            let crc = crc32(data);
            let name_bytes = name.as_bytes();
            let size = data.len() as u32;
            let name_len = name_bytes.len() as u16;

            // Local file header
            out.extend_from_slice(&0x0403_4b50_u32.to_le_bytes());
            out.extend_from_slice(&20_u16.to_le_bytes()); // version
            out.extend_from_slice(&0_u16.to_le_bytes()); // flags
            out.extend_from_slice(&0_u16.to_le_bytes()); // method 0 = store
            out.extend_from_slice(&0_u16.to_le_bytes()); // time
            out.extend_from_slice(&0_u16.to_le_bytes()); // date
            out.extend_from_slice(&crc.to_le_bytes());
            out.extend_from_slice(&size.to_le_bytes());
            out.extend_from_slice(&size.to_le_bytes());
            out.extend_from_slice(&name_len.to_le_bytes());
            out.extend_from_slice(&0_u16.to_le_bytes()); // extra len
            out.extend_from_slice(name_bytes);
            out.extend_from_slice(data);

            // Central directory header
            central.extend_from_slice(&0x0201_4b50_u32.to_le_bytes());
            central.extend_from_slice(&20_u16.to_le_bytes());
            central.extend_from_slice(&20_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&crc.to_le_bytes());
            central.extend_from_slice(&size.to_le_bytes());
            central.extend_from_slice(&size.to_le_bytes());
            central.extend_from_slice(&name_len.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u16.to_le_bytes());
            central.extend_from_slice(&0_u32.to_le_bytes());
            central.extend_from_slice(&offset.to_le_bytes());
            central.extend_from_slice(name_bytes);
        }
        let cd_offset = out.len() as u32;
        let cd_size = central.len() as u32;
        out.extend_from_slice(&central);
        let count = entries.len() as u16;
        out.extend_from_slice(&0x0605_4b50_u32.to_le_bytes());
        out.extend_from_slice(&0_u16.to_le_bytes());
        out.extend_from_slice(&0_u16.to_le_bytes());
        out.extend_from_slice(&count.to_le_bytes());
        out.extend_from_slice(&count.to_le_bytes());
        out.extend_from_slice(&cd_size.to_le_bytes());
        out.extend_from_slice(&cd_offset.to_le_bytes());
        out.extend_from_slice(&0_u16.to_le_bytes());
        out
    }

    fn crc32(data: &[u8]) -> u32 {
        let mut crc = 0xFFFF_FFFF_u32;
        for &b in data {
            crc ^= u32::from(b);
            for _ in 0..8 {
                let mask = (crc & 1).wrapping_neg();
                crc = (crc >> 1) ^ (0xEDB8_8320 & mask);
            }
        }
        !crc
    }

    fn spawn_mock_http(routes: HashMap<String, Vec<u8>>) -> (String, Arc<Mutex<bool>>, thread::JoinHandle<()>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        listener.set_nonblocking(true).unwrap();
        let stop = Arc::new(Mutex::new(false));
        let stop_ref = Arc::clone(&stop);
        let handle = thread::spawn(move || {
            loop {
                if *stop_ref.lock().unwrap() {
                    break;
                }
                match listener.accept() {
                    Ok((mut conn, _)) => {
                        let _ = conn.set_nonblocking(false);
                        let mut buf = [0u8; 4096];
                        let n = conn.read(&mut buf).unwrap_or(0);
                        let req = String::from_utf8_lossy(&buf[..n]);
                        let path = req
                            .lines()
                            .next()
                            .and_then(|l| l.split_whitespace().nth(1))
                            .unwrap_or("/");
                        if let Some(body) = routes.get(path) {
                            let head = format!(
                                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                                body.len()
                            );
                            let _ = conn.write_all(head.as_bytes());
                            let _ = conn.write_all(body);
                        } else {
                            let _ = conn.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        }
                        let _ = conn.flush();
                    }
                    Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        thread::sleep(Duration::from_millis(10));
                    }
                    Err(_) => break,
                }
            }
        });
        (format!("http://{addr}"), stop, handle)
    }

    #[test]
    fn semver_ordering_and_url_security_validation() {
        let v1_beta = SemVer::parse("v0.2.0-beta.1").unwrap();
        let v1_beta2 = SemVer::parse("v0.2.0-beta.2").unwrap();
        let v1_stable = SemVer::parse("0.2.0").unwrap();
        assert!(v1_beta < v1_beta2);
        assert!(v1_beta2 < v1_stable);

        assert!(validate_release_url("https://api.github.com/repos/ObsidianNetwork/Sims3Online/releases", false).is_ok());
        assert!(validate_release_url("https://objects.githubusercontent.com/some/asset.zip", false).is_ok());
        assert!(validate_release_url("https://evil.example.com/asset.zip", false).is_err());
        assert!(validate_release_url("http://github.com/a/b", false).is_err());
        assert!(validate_release_url("https://user:pass@github.com/a/b", false).is_err());
        assert!(validate_release_url("http://127.0.0.1:8080/releases", false).is_err());
        assert!(validate_release_url("http://127.0.0.1:8080/releases", true).is_ok());
    }

    #[test]
    fn handles_empty_releases_and_channel_filtering_over_loopback_http() {
        let mut routes = HashMap::new();
        routes.insert("/empty".to_string(), b"[]".to_vec());
        routes.insert(
            "/releases".to_string(),
            br#"[
                {"tag_name":"v0.2.0","name":"Stable 0.2","body":"Stable notes","prerelease":false,"draft":false,"html_url":"https://github.com/ObsidianNetwork/Sims3Online/releases/tag/v0.2.0","assets":[]},
                {"tag_name":"v0.3.0-beta.1","name":"Beta 0.3","body":"Beta notes","prerelease":true,"draft":false,"html_url":"https://github.com/ObsidianNetwork/Sims3Online/releases/tag/v0.3.0-beta.1","assets":[]},
                {"tag_name":"v0.4.0","name":"Draft","body":"","prerelease":false,"draft":true,"html_url":"","assets":[]}
            ]"#
            .to_vec(),
        );
        let (base, stop, handle) = spawn_mock_http(routes);
        let cfg = LauncherConfig::default();

        let empty = check_for_updates(
            &cfg,
            Some(UpdateChannel::Stable),
            Some(&format!("{base}/empty")),
            &SystemHttpTransport,
        )
        .expect("0 releases must not error");
        assert!(!empty.update_available);
        assert!(empty.releases.is_empty());

        let stable = check_for_updates(
            &cfg,
            Some(UpdateChannel::Stable),
            Some(&format!("{base}/releases")),
            &SystemHttpTransport,
        )
        .expect("stable check");
        assert!(stable.update_available);
        assert_eq!(stable.latest.as_ref().unwrap().tag_name, "v0.2.0");
        assert_eq!(stable.releases.len(), 1);

        let beta = check_for_updates(
            &cfg,
            Some(UpdateChannel::Beta),
            Some(&format!("{base}/releases")),
            &SystemHttpTransport,
        )
        .expect("beta check");
        assert!(beta.update_available);
        assert_eq!(beta.latest.as_ref().unwrap().tag_name, "v0.3.0-beta.1");
        assert_eq!(beta.releases.len(), 2);

        *stop.lock().unwrap() = true;
        let _ = handle.join();
    }

    #[test]
    fn chooses_the_player_archive_from_a_tagged_release() {
        let asset = |name: &str| ReleaseAsset {
            name: name.to_string(),
            download_url: String::new(),
            size: 0,
        };
        let mut assets = vec![
            asset("simlink_headless_server-win-x64-v0.2.0.zip"),
            asset("Sims3Online-linux-x64-v0.2.0.tar.gz"),
            asset("SHA256SUMS.txt"),
        ];
        assert!(select_archive_asset(&assets).is_none());
        assets.push(asset("extras-win.zip"));
        for prefix in ["SimsOnline", "Sims3Online"] {
            let bundle = asset(&format!("{prefix}-win-x64-v0.2.0.zip"));
            assets.push(bundle.clone());
            assert_eq!(select_archive_asset(&assets), Some(&bundle));
            assets.pop();
        }
    }

    #[test]
    fn verifies_sha256_unpacks_valid_archive_and_rejects_tampered_or_missing_checksum() {
        let zip_bytes = make_stored_zip(&[
            ("runtime-marker.txt", b"hello-sims3online"),
            ("sims3online_launcher.exe", b"new-exe"),
        ]);
        let good_sha = sha256_hex(&zip_bytes);
        let sums = format!("{good_sha}  Sims3Online-win64.zip\n").into_bytes();

        let mut tampered_zip = zip_bytes.clone();
        tampered_zip[0] ^= 0xFF;

        let listener_routes_port_placeholder = 1;
        let _ = listener_routes_port_placeholder;

        // Build routes after knowing port via mutable map? We can construct server first with shared map!
        let routes = Arc::new(Mutex::new(HashMap::<String, Vec<u8>>::new()));
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let base = format!("http://{addr}");

        let rel_good = format!(
            r#"[{{"tag_name":"v0.2.0","name":"v0.2.0","body":"Notes","prerelease":false,"draft":false,"html_url":"","assets":[{{"name":"Sims3Online-win64.zip","browser_download_url":"{base}/good.zip","size":{}}},{{"name":"SHA256SUMS.txt","browser_download_url":"{base}/SHA256SUMS.txt","size":{}}}]}}]"#,
            zip_bytes.len(),
            sums.len()
        );
        let rel_tampered = format!(
            r#"[{{"tag_name":"v0.2.0","name":"v0.2.0","body":"Notes","prerelease":false,"draft":false,"html_url":"","assets":[{{"name":"Sims3Online-win64.zip","browser_download_url":"{base}/tampered.zip","size":{}}},{{"name":"SHA256SUMS.txt","browser_download_url":"{base}/SHA256SUMS.txt","size":{}}}]}}]"#,
            tampered_zip.len(),
            sums.len()
        );
        let rel_nosums = format!(
            r#"[{{"tag_name":"v0.2.0","name":"v0.2.0","body":"Notes","prerelease":false,"draft":false,"html_url":"","assets":[{{"name":"Sims3Online-win64.zip","browser_download_url":"{base}/good.zip","size":{}}}]}}]"#,
            zip_bytes.len()
        );

        {
            let mut map = routes.lock().unwrap();
            map.insert("/rel-good".to_string(), rel_good.into_bytes());
            map.insert("/rel-tampered".to_string(), rel_tampered.into_bytes());
            map.insert("/rel-nosums".to_string(), rel_nosums.into_bytes());
            map.insert("/good.zip".to_string(), zip_bytes);
            map.insert("/tampered.zip".to_string(), tampered_zip);
            map.insert("/SHA256SUMS.txt".to_string(), sums);
        }

        listener.set_nonblocking(true).unwrap();
        let stop = Arc::new(Mutex::new(false));
        let stop_ref = Arc::clone(&stop);
        let routes_ref = Arc::clone(&routes);
        let handle = thread::spawn(move || {
            loop {
                if *stop_ref.lock().unwrap() {
                    break;
                }
                match listener.accept() {
                    Ok((mut conn, _)) => {
                        let _ = conn.set_nonblocking(false);
                        let mut buf = [0u8; 4096];
                        let n = conn.read(&mut buf).unwrap_or(0);
                        let req = String::from_utf8_lossy(&buf[..n]);
                        let path = req
                            .lines()
                            .next()
                            .and_then(|l| l.split_whitespace().nth(1))
                            .unwrap_or("/");
                        let body_opt = routes_ref.lock().unwrap().get(path).cloned();
                        if let Some(body) = body_opt {
                            let head = format!(
                                "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                                body.len()
                            );
                            let _ = conn.write_all(head.as_bytes());
                            let _ = conn.write_all(&body);
                        } else {
                            let _ = conn.write_all(b"HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        }
                        let _ = conn.flush();
                    }
                    Err(ref e) if e.kind() == std::io::ErrorKind::WouldBlock => {
                        thread::sleep(Duration::from_millis(10));
                    }
                    Err(_) => break,
                }
            }
        });

        let data_dir = temp_dir_for("apply");
        let cfg = LauncherConfig::default();

        // Missing checksum fails closed.
        let err_missing = apply_update(
            &cfg,
            &data_dir,
            Some(UpdateChannel::Stable),
            None,
            Some(&format!("{base}/rel-nosums")),
            &SystemHttpTransport,
        )
        .unwrap_err();
        assert!(err_missing.contains("refusing unverified update"));

        // Tampered archive fails closed and refuses extraction.
        let err_tampered = apply_update(
            &cfg,
            &data_dir,
            Some(UpdateChannel::Stable),
            None,
            Some(&format!("{base}/rel-tampered")),
            &SystemHttpTransport,
        )
        .unwrap_err();
        assert!(err_tampered.contains("SHA-256 verification failed"));
        assert!(!data_dir.join("runtime").join("runtime-marker.txt").exists());

        // Valid archive passes SHA-256 and extracts cleanly.
        let applied = apply_update(
            &cfg,
            &data_dir,
            Some(UpdateChannel::Stable),
            None,
            Some(&format!("{base}/rel-good")),
            &SystemHttpTransport,
        )
        .expect("valid update succeeds");
        assert_eq!(applied.sha256, good_sha);
        assert_eq!(
            fs::read_to_string(data_dir.join("runtime").join("runtime-marker.txt")).unwrap(),
            "hello-sims3online"
        );
        assert!(data_dir
            .join("runtime")
            .join("sims3online_launcher.exe.new")
            .is_file());

        *stop.lock().unwrap() = true;
        let _ = handle.join();
        let _ = fs::remove_dir_all(&data_dir);
    }
}

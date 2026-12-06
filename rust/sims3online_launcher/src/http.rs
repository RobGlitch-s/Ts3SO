#![forbid(unsafe_code)]

use std::collections::BTreeMap;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{IpAddr, Ipv4Addr, SocketAddr, TcpStream};
use std::path::PathBuf;
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::Duration;

use crate::compiler::{self, CompileOptions};
use crate::config::{self, LauncherConfig, UpdateChannel};
use crate::game_detect;
use crate::json::{parse_json, JsonObj, JsonValue};
use crate::logs::{LogStore, LogStream};
use crate::session::{HostRequest, JoinRequest, SessionManager};
use crate::updater::{self, SystemHttpTransport, UpdateCheckResult, APP_VERSION};
use crate::wire;

pub const EMBEDDED_INDEX_HTML: &str = include_str!("ui/index.html");
const MAX_HEADER_BYTES: usize = 16 * 1024;
const MAX_BODY_BYTES: usize = 64 * 1024;

#[derive(Debug, Clone)]
pub struct AppState {
    pub data_dir: PathBuf,
    pub repo_root: Option<PathBuf>,
    pub config: Arc<Mutex<LauncherConfig>>,
    pub logs: LogStore,
    pub sessions: SessionManager,
    pub last_update: Arc<Mutex<Option<UpdateCheckResult>>>,
}

impl AppState {
    pub fn new(data_dir: PathBuf, repo_root: Option<PathBuf>) -> Self {
        let loaded = config::load_config(&data_dir).unwrap_or_default();
        Self {
            data_dir,
            repo_root,
            config: Arc::new(Mutex::new(loaded)),
            logs: LogStore::default(),
            sessions: SessionManager::default(),
            last_update: Arc::new(Mutex::new(None)),
        }
    }

    fn current_config(&self) -> LauncherConfig {
        self.config
            .lock()
            .map(|g| g.clone())
            .unwrap_or_default()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HttpRequest {
    pub method: String,
    pub path: String,
    pub query: BTreeMap<String, String>,
    pub body: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HttpResponse {
    pub status_code: u16,
    pub reason: &'static str,
    pub content_type: &'static str,
    pub body: Vec<u8>,
}

impl HttpResponse {
    pub fn html(html: &str) -> Self {
        Self {
            status_code: 200,
            reason: "OK",
            content_type: "text/html; charset=utf-8",
            body: html.as_bytes().to_vec(),
        }
    }

    pub fn json(status_code: u16, reason: &'static str, value: &JsonValue) -> Self {
        Self {
            status_code,
            reason,
            content_type: "application/json; charset=utf-8",
            body: value.to_json_string().into_bytes(),
        }
    }

    pub fn json_error(status_code: u16, reason: &'static str, message: &str) -> Self {
        let payload = JsonObj::new()
            .insert("error", message)
            .insert("status", status_code)
            .build();
        Self::json(status_code, reason, &payload)
    }

    pub fn to_bytes(&self) -> Vec<u8> {
        let header = format!(
            "HTTP/1.1 {} {}\r\n\
             Content-Type: {}\r\n\
             Content-Length: {}\r\n\
             Connection: close\r\n\
             Cache-Control: no-store\r\n\
             X-Content-Type-Options: nosniff\r\n\
             Content-Security-Policy: default-src 'self' 'unsafe-inline' data:; connect-src 'self'\r\n\r\n",
            self.status_code,
            self.reason,
            self.content_type,
            self.body.len()
        );
        let mut out = header.into_bytes();
        out.extend_from_slice(&self.body);
        out
    }
}

/// Enforces that the HTTP server binds exclusively to a loopback address (`127.0.0.1`, `[::1]`, or `localhost`).
pub fn validate_loopback_bind(bind_spec: &str) -> Result<SocketAddr, String> {
    let trimmed = bind_spec.trim();
    if let Some(port_str) = trimmed.strip_prefix("localhost:") {
        let port = port_str
            .parse::<u16>()
            .map_err(|_| format!("invalid port in loopback bind address '{trimmed}'"))?;
        return Ok(SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), port));
    }

    let addr: SocketAddr = trimmed.parse().map_err(|_| {
        format!(
            "refusing non-loopback or unparseable bind address '{trimmed}'; use 127.0.0.1:<port> or [::1]:<port>"
        )
    })?;
    ensure_loopback_socket_addr(addr)
}

pub fn ensure_loopback_socket_addr(addr: SocketAddr) -> Result<SocketAddr, String> {
    if !addr.ip().is_loopback() {
        return Err(format!(
            "refusing to bind non-loopback address '{}'; only 127.0.0.1 or ::1 is permitted",
            addr.ip()
        ));
    }
    Ok(addr)
}

pub fn loopback_bind_for_port(port: u16) -> Result<SocketAddr, String> {
    validate_loopback_bind(&format!("127.0.0.1:{port}"))
}

pub fn read_http_request(stream: &mut TcpStream) -> Result<HttpRequest, HttpResponse> {
    let mut reader = BufReader::new(stream);
    let mut header_bytes = 0usize;

    let mut request_line = String::new();
    let n = reader.read_line(&mut request_line).map_err(|e| {
        HttpResponse::json_error(400, "Bad Request", &format!("failed to read request: {e}"))
    })?;
    if n == 0 {
        return Err(HttpResponse::json_error(400, "Bad Request", "empty request"));
    }
    header_bytes += n;

    let parts: Vec<&str> = request_line
        .trim_end_matches(['\r', '\n'])
        .split_whitespace()
        .collect();
    if parts.len() < 2 {
        return Err(HttpResponse::json_error(
            400,
            "Bad Request",
            "malformed HTTP request line",
        ));
    }
    let method = parts[0].to_ascii_uppercase();
    let target = parts[1];

    let mut content_length: usize = 0;
    loop {
        let mut line = String::new();
        let read = reader.read_line(&mut line).map_err(|e| {
            HttpResponse::json_error(400, "Bad Request", &format!("failed reading headers: {e}"))
        })?;
        if read == 0 {
            break;
        }
        header_bytes += read;
        if header_bytes > MAX_HEADER_BYTES {
            return Err(HttpResponse::json_error(
                431,
                "Request Header Fields Too Large",
                "HTTP headers exceed 16 KiB limit",
            ));
        }
        let trimmed = line.trim_end_matches(['\r', '\n']);
        if trimmed.is_empty() {
            break;
        }
        if let Some((name, val)) = trimmed.split_once(':') {
            if name.trim().eq_ignore_ascii_case("content-length") {
                content_length = val.trim().parse::<usize>().map_err(|_| {
                    HttpResponse::json_error(400, "Bad Request", "invalid Content-Length header")
                })?;
            }
        }
    }

    if content_length > MAX_BODY_BYTES {
        return Err(HttpResponse::json_error(
            413,
            "Payload Too Large",
            "request body exceeds 64 KiB limit",
        ));
    }

    let mut body = vec![0u8; content_length];
    if content_length > 0 {
        reader.read_exact(&mut body).map_err(|e| {
            HttpResponse::json_error(400, "Bad Request", &format!("incomplete request body: {e}"))
        })?;
    }

    let (raw_path, raw_query) = target.split_once('?').unwrap_or((target, ""));
    let path = percent_decode(raw_path);
    let query = parse_query(raw_query);

    Ok(HttpRequest {
        method,
        path,
        query,
        body,
    })
}

pub fn write_http_response(stream: &mut TcpStream, resp: &HttpResponse) -> std::io::Result<()> {
    stream.write_all(&resp.to_bytes())?;
    stream.flush()
}

pub fn parse_query(raw: &str) -> BTreeMap<String, String> {
    let mut map = BTreeMap::new();
    if raw.is_empty() {
        return map;
    }
    for pair in raw.split('&') {
        if pair.is_empty() {
            continue;
        }
        let (k, v) = pair.split_once('=').unwrap_or((pair, ""));
        map.insert(percent_decode(k), percent_decode(v));
    }
    map
}

pub fn percent_decode(input: &str) -> String {
    let bytes = input.as_bytes();
    let mut out = Vec::with_capacity(bytes.len());
    let mut i = 0;
    while i < bytes.len() {
        match bytes[i] {
            b'+' => {
                out.push(b' ');
                i += 1;
            }
            b'%' if i + 2 < bytes.len() => {
                if let (Some(h), Some(l)) = (hex_val(bytes[i + 1]), hex_val(bytes[i + 2])) {
                    out.push((h << 4) | l);
                    i += 3;
                } else {
                    out.push(bytes[i]);
                    i += 1;
                }
            }
            b => {
                out.push(b);
                i += 1;
            }
        }
    }
    String::from_utf8_lossy(&out).into_owned()
}

fn hex_val(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

pub fn handle_request(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let method = req.method.as_str();
    let path = req.path.as_str();

    match (method, path) {
        ("GET", "/") => HttpResponse::html(EMBEDDED_INDEX_HTML),
        ("GET", "/gamepad.js") => HttpResponse {
            status_code: 200,
            reason: "OK",
            content_type: "text/javascript; charset=utf-8",
            body: include_bytes!("ui/gamepad.js").to_vec(),
        },
        ("GET", "/api/health") => {
            let payload = JsonObj::new()
                .insert("ok", true)
                .insert("loopback_only", true)
                .insert("version", APP_VERSION)
                .build();
            HttpResponse::json(200, "OK", &payload)
        }
        ("GET", "/api/status") => handle_get_status(state),
        ("GET", "/api/config") => HttpResponse::json(200, "OK", &state.current_config().to_json()),
        ("POST", "/api/config") => handle_post_config(state, req),
        ("GET", "/api/sims") => handle_get_sims(state, &req.query),
        ("POST", "/api/host") => handle_post_host(state, req),
        ("POST", "/api/join") => handle_post_join(state, req),
        ("POST", "/api/stop") => handle_post_stop(state),
        ("POST", "/api/compile") => handle_post_compile(state, req),
        ("POST", "/api/uninstall") => handle_post_uninstall(state, req),
        ("GET", "/api/updates") => handle_get_updates(state, &req.query),
        ("POST", "/api/updates/check") => handle_post_updates_check(state, req),
        ("POST", "/api/updates/apply") => handle_post_updates_apply(state, req),
        ("POST", "/api/updates/dismiss") => handle_post_updates_dismiss(state, req),
        ("GET", "/api/logs") => {
            let since = req
                .query
                .get("since")
                .and_then(|v| v.parse::<u64>().ok())
                .unwrap_or(0);
            let snap = state.logs.snapshot_since(since);
            HttpResponse::json(200, "OK", &snap.to_json())
        }
        _ if path.starts_with("/api/") => {
            HttpResponse::json_error(404, "Not Found", &format!("unknown API route '{path}'"))
        }
        _ => HttpResponse::json_error(404, "Not Found", &format!("route '{path}' not found")),
    }
}

fn handle_get_status(state: &AppState) -> HttpResponse {
    let cfg = state.current_config();
    let detection = game_detect::detect_environment(
        &cfg,
        &state.data_dir,
        state.repo_root.as_deref(),
    );
    let session = state.sessions.snapshot(&state.data_dir);
    let job = state.logs.snapshot_since(u64::MAX).job;
    let last_update = state.last_update.lock().ok().and_then(|g| g.clone());

    let mut obj = JsonObj::new()
        .insert("version", APP_VERSION)
        .insert("data_dir", state.data_dir.display().to_string())
        .insert("config", cfg.to_json())
        .insert("detection", detection.to_json())
        .insert("session", session.to_json())
        .insert("job", job.to_json());
    obj = match last_update {
        Some(up) => obj.insert("update", up.to_json()),
        None => obj.insert("update", JsonValue::Null),
    };
    HttpResponse::json(200, "OK", &obj.build())
}

fn handle_post_config(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body_val = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let updated = {
        let Ok(mut guard) = state.config.lock() else {
            return HttpResponse::json_error(500, "Internal Server Error", "config lock poisoned");
        };
        let mut candidate = guard.clone();
        if let Err(err) = candidate.apply_patch(&body_val) {
            return HttpResponse::json_error(400, "Bad Request", &err);
        }
        if let Err(err) = config::save_config(&state.data_dir, &candidate) {
            return HttpResponse::json_error(500, "Internal Server Error", &err);
        }
        *guard = candidate.clone();
        candidate
    };
    HttpResponse::json(200, "OK", &updated.to_json())
}

fn handle_get_sims(state: &AppState, query: &BTreeMap<String, String>) -> HttpResponse {
    let cfg = state.current_config();
    let server = query
        .get("server")
        .map(String::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(cfg.last_server.as_str());
    if server.is_empty() {
        return HttpResponse::json_error(400, "Bad Request", "missing 'server' parameter");
    }
    let player = query
        .get("player")
        .and_then(|v| v.parse::<u8>().ok())
        .unwrap_or(cfg.player_slot);

    match wire::query_server_sims(server, player, Duration::from_secs(15)) {
        Ok(sims) => {
            let arr: Vec<JsonValue> = sims.iter().map(wire::SimInfo::to_json).collect();
            let payload = JsonObj::new()
                .insert("server", server)
                .insert("count", arr.len())
                .insert("sims", JsonValue::Array(arr))
                .build();
            HttpResponse::json(200, "OK", &payload)
        }
        Err(err) => HttpResponse::json_error(502, "Bad Gateway", &err),
    }
}

fn handle_post_host(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let mut cfg = state.current_config();
    let save = body
        .get("save")
        .and_then(JsonValue::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(cfg.last_save.as_str())
        .to_string();
    let bind = body
        .get("bind")
        .and_then(JsonValue::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(cfg.host_bind.as_str())
        .to_string();
    let dry_run = body
        .get("dry_run")
        .and_then(JsonValue::as_bool)
        .unwrap_or(false);

    let host_req = HostRequest {
        save: save.clone(),
        bind: bind.clone(),
        dry_run,
    };
    let plan = match state.sessions.plan_host(
        &cfg,
        &state.data_dir,
        state.repo_root.as_deref(),
        &host_req,
    ) {
        Ok(p) => p,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };

    if !dry_run {
        if !save.is_empty() {
            cfg.last_save = save;
        }
        cfg.host_bind = bind;
        persist_config_best_effort(state, &cfg);
    }

    let job_id = match state.logs.try_start_job("host", dry_run) {
        Ok(id) => id,
        Err(err) => return HttpResponse::json_error(409, "Conflict", &err),
    };
    match state
        .sessions
        .start_planned(&plan, &state.data_dir, &state.logs, job_id, false)
    {
        Ok(info) => {
            state.logs.finish_job(job_id, 0, None);
            let payload = JsonObj::new()
                .insert("accepted", true)
                .insert("job_id", job_id)
                .insert("plan", plan.to_json())
                .insert("session", info.to_json())
                .build();
            HttpResponse::json(202, "Accepted", &payload)
        }
        Err(err) => {
            state.logs.push(job_id, LogStream::Stderr, &err);
            state.logs.finish_job(job_id, 1, Some(err.clone()));
            HttpResponse::json_error(409, "Conflict", &err)
        }
    }
}

fn handle_post_join(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let mut cfg = state.current_config();
    let server = body
        .get("server")
        .and_then(JsonValue::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(cfg.last_server.as_str())
        .to_string();
    let sim = body
        .get("sim")
        .and_then(JsonValue::as_str)
        .unwrap_or("")
        .trim()
        .to_string();
    let player = body
        .get("player")
        .and_then(JsonValue::as_u64)
        .and_then(|n| u8::try_from(n).ok())
        .unwrap_or(cfg.player_slot);
    let display = body
        .get("display")
        .and_then(JsonValue::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .unwrap_or(cfg.player_name.as_str())
        .to_string();
    let dry_run = body
        .get("dry_run")
        .and_then(JsonValue::as_bool)
        .unwrap_or(false);

    let join_req = JoinRequest {
        server: server.clone(),
        sim,
        player,
        display: display.clone(),
        dry_run,
    };
    let plan = match state.sessions.plan_join(
        &cfg,
        &state.data_dir,
        state.repo_root.as_deref(),
        &join_req,
    ) {
        Ok(p) => p,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };

    let job_id = match state.logs.try_start_job("join", dry_run) {
        Ok(id) => id,
        Err(err) => return HttpResponse::json_error(409, "Conflict", &err),
    };
    match state
        .sessions
        .start_planned(&plan, &state.data_dir, &state.logs, job_id, false)
    {
        Ok(info) => {
            if !dry_run {
                cfg.record_recent_server(&server);
                cfg.player_slot = player;
                cfg.player_name = display;
                persist_config_best_effort(state, &cfg);
            }
            state.logs.finish_job(job_id, 0, None);
            let payload = JsonObj::new()
                .insert("accepted", true)
                .insert("job_id", job_id)
                .insert("plan", plan.to_json())
                .insert("session", info.to_json())
                .build();
            HttpResponse::json(202, "Accepted", &payload)
        }
        Err(err) => {
            state.logs.push(job_id, LogStream::Stderr, &err);
            state.logs.finish_job(job_id, 1, Some(err.clone()));
            HttpResponse::json_error(409, "Conflict", &err)
        }
    }
}

fn handle_post_stop(state: &AppState) -> HttpResponse {
    match state.sessions.stop(&state.data_dir) {
        Ok(stopped_pid) => {
            let mut obj = JsonObj::new().insert("ok", true);
            obj = match stopped_pid {
                Some(pid) => obj.insert("stopped_pid", u64::from(pid)),
                None => obj.insert("stopped_pid", JsonValue::Null),
            };
            HttpResponse::json(200, "OK", &obj.build())
        }
        Err(err) => HttpResponse::json_error(500, "Internal Server Error", &err),
    }
}

fn handle_post_compile(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let cfg = state.current_config();
    let opts = CompileOptions {
        game_dir: body
            .get("game_dir")
            .and_then(JsonValue::as_str)
            .map(ToString::to_string),
        profile_dir: body
            .get("profile_dir")
            .and_then(JsonValue::as_str)
            .map(ToString::to_string),
        dry_run: body
            .get("dry_run")
            .and_then(JsonValue::as_bool)
            .unwrap_or(false),
        skip_version_check: body
            .get("skip_version_check")
            .and_then(JsonValue::as_bool)
            .unwrap_or(false),
    };
    let plan = match compiler::plan_compile(
        &cfg,
        &state.data_dir,
        state.repo_root.as_deref(),
        &opts,
    ) {
        Ok(p) => p,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };

    let job_id = match state.logs.try_start_job("compile", plan.dry_run) {
        Ok(id) => id,
        Err(err) => return HttpResponse::json_error(409, "Conflict", &err),
    };

    let logs = state.logs.clone();
    let plan_clone = plan.clone();
    thread::spawn(move || match compiler::execute_compile_plan(&plan_clone, &logs, job_id, false) {
        Ok(()) => logs.finish_job(job_id, 0, None),
        Err(err) => {
            logs.push(job_id, LogStream::Stderr, &err);
            logs.finish_job(job_id, 1, Some(err));
        }
    });

    let payload = JsonObj::new()
        .insert("accepted", true)
        .insert("job_id", job_id)
        .insert("plan", plan.to_json())
        .build();
    HttpResponse::json(202, "Accepted", &payload)
}

fn handle_post_uninstall(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let dry_run = body
        .get("dry_run")
        .and_then(JsonValue::as_bool)
        .unwrap_or(false);
    let cfg = state.current_config();
    let plan = match compiler::plan_uninstall(
        &cfg,
        &state.data_dir,
        state.repo_root.as_deref(),
        dry_run,
    ) {
        Ok(p) => p,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };

    let job_id = match state.logs.try_start_job("uninstall", plan.dry_run) {
        Ok(id) => id,
        Err(err) => return HttpResponse::json_error(409, "Conflict", &err),
    };

    let logs = state.logs.clone();
    let plan_clone = plan.clone();
    thread::spawn(move || match compiler::execute_compile_plan(&plan_clone, &logs, job_id, false) {
        Ok(()) => logs.finish_job(job_id, 0, None),
        Err(err) => {
            logs.push(job_id, LogStream::Stderr, &err);
            logs.finish_job(job_id, 1, Some(err));
        }
    });

    let payload = JsonObj::new()
        .insert("accepted", true)
        .insert("job_id", job_id)
        .insert("plan", plan.to_json())
        .build();
    HttpResponse::json(202, "Accepted", &payload)
}

fn handle_get_updates(state: &AppState, query: &BTreeMap<String, String>) -> HttpResponse {
    let channel = match query.get("channel") {
        Some(raw) => match UpdateChannel::from_str(raw) {
            Ok(ch) => Some(ch),
            Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
        },
        None => None,
    };
    let releases_url = query.get("releases_url").map(String::as_str);
    let cfg = state.current_config();
    match updater::check_for_updates(&cfg, channel, releases_url, &SystemHttpTransport) {
        Ok(res) => {
            if let Ok(mut guard) = state.last_update.lock() {
                *guard = Some(res.clone());
            }
            HttpResponse::json(200, "OK", &res.to_json())
        }
        Err(err) => HttpResponse::json_error(502, "Bad Gateway", &err),
    }
}

fn handle_post_updates_check(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let channel = match body.get("channel").and_then(JsonValue::as_str) {
        Some(raw) => match UpdateChannel::from_str(raw) {
            Ok(ch) => Some(ch),
            Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
        },
        None => None,
    };
    let releases_url = body.get("releases_url").and_then(JsonValue::as_str);
    let cfg = state.current_config();
    match updater::check_for_updates(&cfg, channel, releases_url, &SystemHttpTransport) {
        Ok(res) => {
            if let Ok(mut guard) = state.last_update.lock() {
                *guard = Some(res.clone());
            }
            HttpResponse::json(200, "OK", &res.to_json())
        }
        Err(err) => HttpResponse::json_error(502, "Bad Gateway", &err),
    }
}

fn handle_post_updates_apply(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let channel = match body.get("channel").and_then(JsonValue::as_str) {
        Some(raw) => match UpdateChannel::from_str(raw) {
            Ok(ch) => Some(ch),
            Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
        },
        None => None,
    };
    let version = body
        .get("version")
        .and_then(JsonValue::as_str)
        .map(ToString::to_string);
    let releases_url = body
        .get("releases_url")
        .and_then(JsonValue::as_str)
        .map(ToString::to_string);

    let cfg = state.current_config();
    let job_id = match state.logs.try_start_job("update-apply", false) {
        Ok(id) => id,
        Err(err) => return HttpResponse::json_error(409, "Conflict", &err),
    };

    let state_clone = state.clone();
    thread::spawn(move || {
        state_clone.logs.set_stage(job_id, "Downloading & verifying release");
        state_clone
            .logs
            .push(job_id, LogStream::Meta, "Checking GitHub Releases & SHA-256...");
        match updater::apply_update(
            &cfg,
            &state_clone.data_dir,
            channel,
            version.as_deref(),
            releases_url.as_deref(),
            &SystemHttpTransport,
        ) {
            Ok(applied) => {
                state_clone.logs.set_stage(job_id, "Update staged");
                state_clone.logs.push(
                    job_id,
                    LogStream::Meta,
                    format!(
                        "Verified {} ({}) and extracted into {}",
                        applied.version, applied.asset_name, applied.runtime_dir
                    ),
                );
                state_clone.logs.finish_job(job_id, 0, None);
            }
            Err(err) => {
                state_clone.logs.push(job_id, LogStream::Stderr, &err);
                state_clone.logs.finish_job(job_id, 1, Some(err));
            }
        }
    });

    let payload = JsonObj::new()
        .insert("accepted", true)
        .insert("job_id", job_id)
        .build();
    HttpResponse::json(202, "Accepted", &payload)
}

fn handle_post_updates_dismiss(state: &AppState, req: &HttpRequest) -> HttpResponse {
    let body = match parse_json_body(&req.body) {
        Ok(v) => v,
        Err(err) => return HttpResponse::json_error(400, "Bad Request", &err),
    };
    let tag = body
        .get("tag")
        .and_then(JsonValue::as_str)
        .map(str::trim)
        .filter(|s| !s.is_empty())
        .map(ToString::to_string);

    if let Ok(mut guard) = state.config.lock() {
        guard.dismissed_release_notes = tag;
        let _ = config::save_config(&state.data_dir, &guard);
    }
    HttpResponse::json(200, "OK", &JsonObj::new().insert("ok", true).build())
}

fn persist_config_best_effort(state: &AppState, updated: &LauncherConfig) {
    if let Ok(mut guard) = state.config.lock() {
        *guard = updated.clone();
    }
    let _ = config::save_config(&state.data_dir, updated);
}

fn parse_json_body(raw: &[u8]) -> Result<JsonValue, String> {
    if raw.is_empty() || raw.iter().all(u8::is_ascii_whitespace) {
        return Ok(JsonValue::object());
    }
    let text =
        std::str::from_utf8(raw).map_err(|e| format!("request body is not valid UTF-8: {e}"))?;
    parse_json(text)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn enforces_loopback_only_bind_guard() {
        assert_eq!(
            validate_loopback_bind("127.0.0.1:34080").expect("ipv4 loopback"),
            SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), 34080)
        );
        assert_eq!(
            validate_loopback_bind("127.0.0.1:0").expect("ephemeral loopback"),
            SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), 0)
        );
        let v6 = validate_loopback_bind("[::1]:34080").expect("ipv6 loopback");
        assert_eq!(v6.ip(), IpAddr::V6(std::net::Ipv6Addr::LOCALHOST));
        assert_eq!(
            validate_loopback_bind("localhost:34080").expect("localhost"),
            SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), 34080)
        );

        assert!(validate_loopback_bind("0.0.0.0:34080").is_err());
        assert!(validate_loopback_bind("[::]:34080").is_err());
        assert!(validate_loopback_bind("192.168.1.25:34080").is_err());
        assert!(validate_loopback_bind("10.0.0.5:34080").is_err());
        assert!(validate_loopback_bind("example.com:34080").is_err());
    }

    #[test]
    fn decodes_percent_encoded_query_parameters() {
        let parsed = parse_query("server=100.64.0.2%3A34019&sim=Agnes+Crumplebottom");
        assert_eq!(
            parsed.get("server").map(String::as_str),
            Some("100.64.0.2:34019")
        );
        assert_eq!(
            parsed.get("sim").map(String::as_str),
            Some("Agnes Crumplebottom")
        );
    }

    #[test]
    fn http_responses_include_security_headers() {
        let resp = HttpResponse::html("<html><body>ok</body></html>");
        let wire = String::from_utf8(resp.to_bytes()).expect("utf8 response");
        assert!(wire.starts_with("HTTP/1.1 200 OK\r\n"));
        assert!(wire.contains("X-Content-Type-Options: nosniff\r\n"));
        assert!(wire.contains("Cache-Control: no-store\r\n"));
        assert!(wire.contains("Content-Security-Policy:"));
    }
}

#![forbid(unsafe_code)]

#[cfg(test)]
use std::net::SocketAddr;
use std::net::TcpListener;
use std::path::Path;
use std::process::{Command, Stdio};
#[cfg(test)]
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread;
use std::time::Duration;

use crate::http::{
    ensure_loopback_socket_addr, handle_request, loopback_bind_for_port, read_http_request,
    write_http_response, AppState,
};

#[cfg(test)]
pub struct RunningServer {
    pub local_addr: SocketAddr,
    stop_flag: Arc<AtomicBool>,
    handle: Option<thread::JoinHandle<()>>,
}

#[cfg(test)]
impl RunningServer {
    pub fn shutdown(mut self) {
        self.stop_flag.store(true, Ordering::SeqCst);
        let _ = std::net::TcpStream::connect(self.local_addr);
        if let Some(h) = self.handle.take() {
            let _ = h.join();
        }
    }
}

/// Binds strictly on `127.0.0.1:<port>` (passing `0` picks an ephemeral loopback port).
pub fn bind_loopback_listener(port: u16) -> Result<TcpListener, String> {
    let target = ensure_loopback_socket_addr(loopback_bind_for_port(port)?)?;
    let listener = TcpListener::bind(target)
        .map_err(|e| format!("failed to bind loopback HTTP server at {target}: {e}"))?;
    let actual = listener
        .local_addr()
        .map_err(|e| format!("failed reading bound socket address: {e}"))?;
    ensure_loopback_socket_addr(actual)?;
    Ok(listener)
}

#[cfg(test)]
pub fn start_server_on_listener(
    listener: TcpListener,
    data_dir: &Path,
    repo_root: Option<&Path>,
) -> Result<RunningServer, String> {
    let local_addr = listener
        .local_addr()
        .map_err(|e| format!("failed reading listener local_addr: {e}"))?;
    ensure_loopback_socket_addr(local_addr)?;

    let stop_flag = Arc::new(AtomicBool::new(false));
    let stop_clone = Arc::clone(&stop_flag);
    let state = Arc::new(AppState::new(
        data_dir.to_path_buf(),
        repo_root.map(Path::to_path_buf),
    ));

    let handle = thread::Builder::new()
        .name("launcher-http".to_string())
        .spawn(move || {
            for stream in listener.incoming() {
                if stop_clone.load(Ordering::SeqCst) {
                    break;
                }
                let Ok(mut conn) = stream else {
                    continue;
                };
                if stop_clone.load(Ordering::SeqCst) {
                    break;
                }
                let state_ref = Arc::clone(&state);
                thread::spawn(move || {
                    let _ = conn.set_read_timeout(Some(Duration::from_secs(5)));
                    let _ = conn.set_write_timeout(Some(Duration::from_secs(10)));
                    let resp = match read_http_request(&mut conn) {
                        Ok(req) => handle_request(&state_ref, &req),
                        Err(err_resp) => err_resp,
                    };
                    let _ = write_http_response(&mut conn, &resp);
                });
            }
        })
        .map_err(|e| format!("failed to spawn HTTP server thread: {e}"))?;

    Ok(RunningServer {
        local_addr,
        stop_flag,
        handle: Some(handle),
    })
}

/// Runs the desktop UI server in the foreground until Ctrl+C / process exit.
pub fn run_ui_server(
    data_dir: &Path,
    repo_root: Option<&Path>,
    port: u16,
    open_browser: bool,
) -> Result<(), String> {
    let listener = bind_loopback_listener(port)?;
    let local_addr = listener
        .local_addr()
        .map_err(|e| format!("failed reading listener address: {e}"))?;
    let url = format!("http://{local_addr}");
    println!("Sims3Online Launcher UI listening on {url} (loopback only)");
    println!("Press Ctrl+C to stop.");

    if open_browser {
        open_desktop_window(&url);
    }

    let state = Arc::new(AppState::new(
        data_dir.to_path_buf(),
        repo_root.map(Path::to_path_buf),
    ));
    for stream in listener.incoming() {
        let Ok(mut conn) = stream else {
            continue;
        };
        let state_ref = Arc::clone(&state);
        thread::spawn(move || {
            let _ = conn.set_read_timeout(Some(Duration::from_secs(5)));
            let _ = conn.set_write_timeout(Some(Duration::from_secs(10)));
            let resp = match read_http_request(&mut conn) {
                Ok(req) => handle_request(&state_ref, &req),
                Err(err_resp) => err_resp,
            };
            let _ = write_http_response(&mut conn, &resp);
        });
    }
    Ok(())
}

/// Opens a native frameless desktop app window using Edge/Chrome `--app=` or system fallback.
pub fn open_desktop_window(url: &str) {
    #[cfg(windows)]
    {
        let app_arg = format!("--app={url}");
        for exe in windows_app_browser_candidates() {
            if let Ok(child) = Command::new(&exe)
                .args([app_arg.as_str(), "--new-window"])
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
            {
                drop(child);
                return;
            }
        }
        if let Ok(child) = Command::new("cmd")
            .args(["/C", "start", "", url])
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn()
        {
            drop(child);
        }
    }

    #[cfg(target_os = "macos")]
    {
        let _ = Command::new("open")
            .arg(url)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn();
    }

    #[cfg(all(unix, not(target_os = "macos")))]
    {
        let app_arg = format!("--app={url}");
        for browser in ["microsoft-edge", "google-chrome", "chromium", "chromium-browser"] {
            if let Ok(child) = Command::new(browser)
                .arg(&app_arg)
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
            {
                drop(child);
                return;
            }
        }
        let _ = Command::new("xdg-open")
            .arg(url)
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .spawn();
    }
}

#[cfg(windows)]
fn windows_app_browser_candidates() -> Vec<String> {
    let mut cands = vec![
        "msedge".to_string(),
        r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe".to_string(),
        r"C:\Program Files\Microsoft\Edge\Application\msedge.exe".to_string(),
        "chrome".to_string(),
        r"C:\Program Files\Google\Chrome\Application\chrome.exe".to_string(),
        r"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe".to_string(),
    ];
    if let Ok(local) = std::env::var("LOCALAPPDATA") {
        cands.push(format!(r"{local}\Microsoft\Edge\Application\msedge.exe"));
        cands.push(format!(r"{local}\Google\Chrome\Application\chrome.exe"));
    }
    cands
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::json::{parse_json, JsonValue};
    use std::fs;
    use std::io::{Read, Write};
    use std::net::TcpStream;
    use std::path::PathBuf;
    use std::time::{SystemTime, UNIX_EPOCH};

    fn http_exchange(addr: SocketAddr, req_raw: &str) -> (u16, String) {
        let mut stream = TcpStream::connect(addr).expect("connect to ephemeral server");
        stream
            .set_read_timeout(Some(Duration::from_secs(15)))
            .expect("set timeout");
        stream.write_all(req_raw.as_bytes()).expect("write request");
        stream.flush().expect("flush");
        let mut buf = String::new();
        stream.read_to_string(&mut buf).expect("read response");
        let (head, body) = buf.split_once("\r\n\r\n").expect("split HTTP head/body");
        let status_code = head
            .lines()
            .next()
            .and_then(|l| l.split_whitespace().nth(1))
            .and_then(|s| s.parse::<u16>().ok())
            .expect("parse status code");
        (status_code, body.to_string())
    }

    fn temp_data_dir(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!(
            "sims3online_srv_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ));
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn serves_player_ui_status_config_compile_and_logs_on_ephemeral_loopback() {
        let data_dir = temp_data_dir("router");
        let game = data_dir.join("FakeGame");
        let profile = data_dir.join("FakeProfile");
        let kit = data_dir.join("FakeKit");
        fs::create_dir_all(game.join("Game").join("Bin")).unwrap();
        fs::write(game.join("Game").join("Bin").join("TS3W.exe"), b"stub").unwrap();
        fs::create_dir_all(&profile).unwrap();
        fs::create_dir_all(&kit).unwrap();
        fs::write(kit.join("install.ps1"), b"").unwrap();
        fs::write(kit.join("build-fork.ps1"), b"").unwrap();

        let listener = bind_loopback_listener(0).expect("bind 127.0.0.1:0");
        let server = start_server_on_listener(listener, &data_dir, None).expect("start server");
        let addr = server.local_addr;
        assert!(addr.ip().is_loopback());

        let (code, html) = http_exchange(addr, "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        assert_eq!(code, 200);
        assert!(html.contains("Sims3Online"));
        assert!(!html.contains("https://cdn"));

        let (code, health) =
            http_exchange(addr, "GET /api/health HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        assert_eq!(code, 200);
        assert!(health.contains("\"loopback_only\":true"));

        // Save config via POST /api/config
        let cfg_payload = format!(
            r#"{{"player_name":"Tess","game_dir":{},"profile_dir":{},"runtime_dir":{}}}"#,
            JsonValue::String(game.display().to_string()).to_json_string(),
            JsonValue::String(profile.display().to_string()).to_json_string(),
            JsonValue::String(kit.display().to_string()).to_json_string(),
        );
        let cfg_req = format!(
            "POST /api/config HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{}",
            cfg_payload.len(),
            cfg_payload
        );
        let (code, cfg_body) = http_exchange(addr, &cfg_req);
        assert_eq!(code, 200);
        let cfg_json = parse_json(&cfg_body).unwrap();
        assert_eq!(cfg_json.get("player_name").and_then(JsonValue::as_str), Some("Tess"));

        // GET /api/status reflects saved config & detection
        let (code, status_body) =
            http_exchange(addr, "GET /api/status HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
        assert_eq!(code, 200);
        let status_json = parse_json(&status_body).unwrap();
        assert!(status_json.get("detection").is_some());

        // POST /api/compile (dry_run + skip_version_check) + poll /api/logs
        let comp_payload = r#"{"dry_run":true,"skip_version_check":true}"#;
        let comp_req = format!(
            "POST /api/compile HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: {}\r\n\r\n{}",
            comp_payload.len(),
            comp_payload
        );
        let (code, comp_body) = http_exchange(addr, &comp_req);
        assert_eq!(code, 202);
        assert!(comp_body.contains("build-fork.ps1"));

        let mut logs_collected = String::new();
        let mut cursor = 0_u64;
        for _ in 0..40 {
            let (code, logs_body) = http_exchange(
                addr,
                &format!("GET /api/logs?since={cursor} HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n"),
            );
            assert_eq!(code, 200);
            let logs_json = parse_json(&logs_body).unwrap();
            if let Some(JsonValue::Array(arr)) = logs_json.get("lines") {
                for item in arr {
                    if let Some(line) = item.get("line").and_then(JsonValue::as_str) {
                        logs_collected.push_str(line);
                        logs_collected.push('\n');
                    }
                }
            }
            if let Some(next) = logs_json.get("next_since").and_then(JsonValue::as_u64) {
                cursor = next;
            }
            if logs_json
                .get("job")
                .and_then(|j| j.get("phase"))
                .and_then(JsonValue::as_str)
                == Some("succeeded")
            {
                break;
            }
            thread::sleep(Duration::from_millis(25));
        }
        assert!(logs_collected.contains("dry-run complete"));

        server.shutdown();
        let _ = fs::remove_dir_all(&data_dir);
    }

    #[test]
    fn returns_409_conflict_when_another_job_is_running() {
        let data_dir = temp_data_dir("conflict");
        fs::write(data_dir.join("uninstall.ps1"), b"# stub").unwrap();
        let state = AppState::new(data_dir.clone(), None);
        let _active = state.logs.try_start_job("compile", true).expect("occupy job");
        let req = crate::http::HttpRequest {
            method: "POST".to_string(),
            path: "/api/uninstall".to_string(),
            query: std::collections::BTreeMap::new(),
            body: br#"{"dry_run":true}"#.to_vec(),
        };
        let resp = crate::http::handle_request(&state, &req);
        assert_eq!(resp.status_code, 409);
        let _ = fs::remove_dir_all(&data_dir);
    }
}

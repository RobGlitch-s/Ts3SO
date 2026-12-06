#![forbid(unsafe_code)]

use std::io::{BufReader, Write};
use std::net::{SocketAddr, TcpStream, ToSocketAddrs};
use std::time::{Duration, Instant};

use crate::json::{parse_json, JsonObj, JsonValue};
use crate::roster_json::read_roster_line;

const MAX_LINE_BYTES: usize = 4 * 1024 * 1024;
const MAX_BULK_BYTES: usize = 256 * 1024 * 1024;
const MAX_CHUNK_BYTES: usize = 3_145_632;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SimInfo {
    pub id: String,
    pub name: String,
    pub owner: Option<String>,
}

impl SimInfo {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("id", self.id.as_str())
            .insert("name", self.name.as_str())
            .insert_opt_str("owner", self.owner.as_deref())
            .build()
    }
}

pub struct ServerRoster {
    pub sims: Vec<SimInfo>,
    pub wire: &'static str,
}

pub fn query_server_sims(
    endpoint: &str,
    player_id: u8,
    timeout: Duration,
) -> Result<Vec<SimInfo>, String> {
    query_server_roster(endpoint, player_id, timeout).map(|roster| roster.sims)
}

/// Rust hosts welcome the line hello. A .NET host answers it with its JSON error
/// envelope and stays connected, so the same socket can request the JSON snapshot.
pub fn query_server_roster(
    endpoint: &str,
    player_id: u8,
    timeout: Duration,
) -> Result<ServerRoster, String> {
    let deadline = Instant::now() + timeout;
    let addr = resolve_endpoint(endpoint)?;
    let stream = TcpStream::connect_timeout(&addr, timeout).map_err(|e| {
        format!("the host {endpoint} did not answer ({e}). Is the server running and reachable?")
    })?;
    let _ = stream.set_read_timeout(Some(timeout));
    let _ = stream.set_write_timeout(Some(timeout));

    let mut writer = stream
        .try_clone()
        .map_err(|e| format!("failed cloning TCP stream: {e}"))?;
    let mut reader = BufReader::new(stream);

    writer
        .write_all(b"HELLO|1|ring=1,wfs=1,role=client\n")
        .and_then(|()| writer.flush())
        .map_err(|e| format!("failed sending wire HELLO to {endpoint}: {e}"))?;

    let welcome = read_roster_line(&mut reader, deadline, MAX_LINE_BYTES)?
        .ok_or_else(|| format!("host {endpoint} closed connection before WELCOME"))?;
    if !welcome.starts_with("WELCOME|1|") {
        let json_reply = parse_json(&welcome).ok();
        if json_reply.as_ref().and_then(|event| event.get("$type"))
            .and_then(JsonValue::as_str) == Some("server_error") {
            let remaining = deadline.saturating_duration_since(Instant::now());
            let sims = crate::roster_json::query_json_server_sims(
                &mut reader, &mut writer, player_id, remaining,
            )?;
            return Ok(ServerRoster { sims, wire: "json" });
        }
        return Err(format!("the host refused the line hello: {welcome}"));
    }

    let cmd = format!("CMD|1|RequestSnapshot|1|{player_id}|~\n");
    writer
        .write_all(cmd.as_bytes())
        .and_then(|()| writer.flush())
        .map_err(|e| format!("failed requesting snapshot from {endpoint}: {e}"))?;

    let mut snapshot: Option<String> = None;
    let mut bulk_id: Option<String> = None;
    let mut bulk_next: u64 = 0;
    let mut bulk_count: Option<u64> = None;
    let mut bulk_bytes: Vec<u8> = Vec::new();

    while snapshot.is_none() {
        let line = read_roster_line(&mut reader, deadline, MAX_LINE_BYTES)?
            .ok_or_else(|| "the host closed before the Sims list arrived".to_string())?;
        let fields: Vec<&str> = line.split('|').collect();
        if fields.is_empty() {
            continue;
        }
        match fields[0] {
            "ERR" => {
                if fields.len() != 5 {
                    return Err("bad ERR frame from host".to_string());
                }
                if fields[3] == "RequestSnapshot" && fields[2] == "StaticBootstrapUnsupported" {
                    return Err("This host cannot list Sims. Update the host and refresh the list.".to_string());
                }
                let reason = decode_wire_hex(fields[4])?;
                return Err(format!("the host refused the Sims list: {} {reason}", fields[2]));
            }
            "EV" | "EVT" if fields.len() == 6 && fields[4] == "FullSnapshot" => {
                if bulk_id.is_some() {
                    return Err("bulk_malformed: overlapping FullSnapshot".to_string());
                }
                if let Some(id) = fields[5].strip_prefix('b') {
                    if id.is_empty() || !id.bytes().all(|b| b.is_ascii_digit()) {
                        return Err("bulk_malformed: invalid bulk id".to_string());
                    }
                    bulk_id = Some(id.to_string());
                } else {
                    snapshot = Some(fields[5].to_string());
                }
            }
            "BULK" => {
                let Some(expected_id) = bulk_id.as_deref() else {
                    return Err("bulk_malformed: unexpected BULK frame".to_string());
                };
                if fields.len() != 5 || fields[1] != expected_id {
                    return Err("bulk_malformed: mismatched BULK header".to_string());
                }
                let index = fields[2]
                    .parse::<u64>()
                    .map_err(|_| "bulk_malformed: invalid chunk index".to_string())?;
                let declared_count = fields[3]
                    .parse::<u64>()
                    .map_err(|_| "bulk_malformed: invalid chunk count".to_string())?;
                if declared_count == 0
                    || index != bulk_next
                    || index >= declared_count
                    || bulk_count.is_some_and(|c| c != declared_count)
                {
                    return Err("bulk_malformed: out-of-order or invalid chunk count".to_string());
                }
                let chunk = decode_base64(fields[4])?;
                if chunk.len() > MAX_CHUNK_BYTES
                    || chunk.len() > MAX_BULK_BYTES.saturating_sub(bulk_bytes.len())
                {
                    return Err("bulk_malformed: bulk payload exceeds size limit".to_string());
                }
                bulk_bytes.extend_from_slice(&chunk);
                bulk_count = Some(declared_count);
                bulk_next += 1;
                if bulk_next == declared_count {
                    let text = String::from_utf8(std::mem::take(&mut bulk_bytes))
                        .map_err(|e| format!("invalid UTF-8 in bulk snapshot: {e}"))?;
                    snapshot = Some(text);
                }
            }
            _ => {}
        }
    }

    let sims = parse_full_snapshot_sims(snapshot.as_deref().unwrap_or_default())?;
    Ok(ServerRoster { sims, wire: "line" })
}

pub fn resolve_endpoint(endpoint: &str) -> Result<SocketAddr, String> {
    let trimmed = endpoint.trim();
    if trimmed.is_empty() {
        return Err("server address cannot be empty".to_string());
    }
    let mut addrs = trimmed
        .to_socket_addrs()
        .map_err(|e| format!("invalid server address '{trimmed}' (expected <ip>:<port>): {e}"))?;
    addrs
        .next()
        .ok_or_else(|| format!("could not resolve server address '{trimmed}'"))
}

pub fn parse_full_snapshot_sims(snapshot: &str) -> Result<Vec<SimInfo>, String> {
    let world = split_wire_composite(snapshot, '(', ')', ';')?;
    if world.len() != 6 {
        return Err(format!("bad snapshot: expected 6 world fields, got {}", world.len()));
    }
    let sim_entries = split_wire_composite(&world[4], '[', ']', ',')?;
    let mut sims = Vec::with_capacity(sim_entries.len());
    for sim_text in sim_entries {
        let values = split_wire_composite(&sim_text, '(', ')', ';')?;
        if values.len() != 12 {
            return Err(format!(
                "bad Sim snapshot: expected 12 fields, got {}",
                values.len()
            ));
        }
        let id = values[0].clone();
        let name = decode_wire_hex(&values[1])?;
        let owner = if values[5] == "~" || values[5].is_empty() {
            None
        } else {
            Some(values[5].clone())
        };
        sims.push(SimInfo { id, name, owner });
    }
    Ok(sims)
}

/// Resolves a player's Sim selection (either numeric object ID or first/full name) against live server Sims.
pub fn resolve_sim_selection(sims: &[SimInfo], query: &str, player: u8) -> Result<SimInfo, String> {
    let trimmed = query.trim();
    if trimmed.is_empty() {
        return Err("Sim name or ID is required".to_string());
    }

    if trimmed.bytes().all(|b| b.is_ascii_digit()) {
        let id = trimmed.parse::<u64>()
            .map_err(|_| "Invalid Sim ID. Refresh the Sims list.".to_string())?;
        let found = sims.iter().find(|sim| sim.id.parse::<u64>() == Ok(id))
            .ok_or_else(|| "That Sim is no longer on the host's list. Refresh Sims and choose again.".to_string())?;
        ensure_sim_claimable(found, player)?;
        return Ok(found.clone());
    }

    let lower_query = trimmed.to_ascii_lowercase();
    let mut hits: Vec<&SimInfo> = sims
        .iter()
        .filter(|s| s.name.to_ascii_lowercase().contains(&lower_query))
        .collect();

    let first_exact: Vec<&SimInfo> = hits
        .iter()
        .copied()
        .filter(|s| {
            s.name
                .split_whitespace()
                .next()
                .is_some_and(|first| first.eq_ignore_ascii_case(trimmed))
        })
        .collect();
    if first_exact.len() == 1 {
        hits = first_exact;
    } else {
        let full_exact: Vec<&SimInfo> = hits
            .iter()
            .copied()
            .filter(|s| s.name.eq_ignore_ascii_case(trimmed))
            .collect();
        if full_exact.len() == 1 {
            hits = full_exact;
        }
    }

    if hits.is_empty() {
        return Err(format!(
            "the host's Sims list ({} Sims) has no '{trimmed}'. Refresh Sims and choose again.",
            sims.len()
        ));
    }
    if hits.len() > 1 {
        let names: Vec<&str> = hits.iter().take(8).map(|s| s.name.as_str()).collect();
        return Err(format!(
            "'{trimmed}' matches several Sims: {}. Use the full name or Sim ID.",
            names.join(", ")
        ));
    }

    let chosen = hits[0];
    ensure_sim_claimable(chosen, player)?;
    Ok(chosen.clone())
}

fn ensure_sim_claimable(sim: &SimInfo, player: u8) -> Result<(), String> {
    if let Some(owner) = sim.owner.as_deref() {
        let player_str = player.to_string();
        if owner != player_str {
            return Err(format!(
                "{} is already claimed by player {owner}. Pick another Sim.",
                sim.name
            ));
        }
    }
    Ok(())
}

pub fn split_wire_composite(
    text: &str,
    open: char,
    close: char,
    separator: char,
) -> Result<Vec<String>, String> {
    let chars: Vec<char> = text.chars().collect();
    if chars.len() < 2 || chars[0] != open || chars[chars.len() - 1] != close {
        return Err("bad composite".to_string());
    }
    if chars.len() == 2 {
        return Ok(Vec::new());
    }
    let inner = &chars[1..chars.len() - 1];
    let mut closers: Vec<char> = Vec::new();
    let mut out = Vec::new();
    let mut start = 0usize;

    for (i, &c) in inner.iter().enumerate() {
        if c == '(' {
            closers.push(')');
        } else if c == '[' {
            closers.push(']');
        } else if c == ')' || c == ']' {
            if closers.pop() != Some(c) {
                return Err("bad composite".to_string());
            }
        } else if c == separator && closers.is_empty() {
            out.push(inner[start..i].iter().collect());
            start = i + 1;
        }
    }
    if !closers.is_empty() {
        return Err("bad composite".to_string());
    }
    out.push(inner[start..].iter().collect());
    Ok(out)
}

pub fn decode_wire_hex(text: &str) -> Result<String, String> {
    let bytes = text.as_bytes();
    if !bytes.len().is_multiple_of(2) {
        return Err("bad hex".to_string());
    }
    let mut decoded = Vec::with_capacity(bytes.len() / 2);
    for pair in bytes.as_chunks::<2>().0 {
        let hi = hex_nibble(pair[0]).ok_or_else(|| "bad hex".to_string())?;
        let lo = hex_nibble(pair[1]).ok_or_else(|| "bad hex".to_string())?;
        decoded.push((hi << 4) | lo);
    }
    String::from_utf8(decoded).map_err(|e| format!("bad UTF-8 in wire hex: {e}"))
}

fn hex_nibble(b: u8) -> Option<u8> {
    match b {
        b'0'..=b'9' => Some(b - b'0'),
        b'a'..=b'f' => Some(b - b'a' + 10),
        b'A'..=b'F' => Some(b - b'A' + 10),
        _ => None,
    }
}

pub fn decode_base64(input: &str) -> Result<Vec<u8>, String> {
    let clean: Vec<u8> = input
        .bytes()
        .filter(|b| !b.is_ascii_whitespace())
        .collect();
    if !clean.len().is_multiple_of(4) {
        return Err("invalid base64 length".to_string());
    }
    let mut out = Vec::with_capacity((clean.len() / 4) * 3);
    let total_groups = clean.len() / 4;
    for (idx, chunk) in clean.as_chunks::<4>().0.iter().enumerate() {
        let is_last = idx + 1 == total_groups;
        let pad = match (chunk[2], chunk[3]) {
            (b'=', b'=') => {
                if !is_last {
                    return Err("invalid base64 padding position".to_string());
                }
                2
            }
            (_, b'=') => {
                if !is_last {
                    return Err("invalid base64 padding position".to_string());
                }
                1
            }
            (b'=', _) => return Err("malformed base64 padding".to_string()),
            _ => 0,
        };
        let a = b64_val(chunk[0]).ok_or_else(|| "invalid base64 character".to_string())?;
        let b = b64_val(chunk[1]).ok_or_else(|| "invalid base64 character".to_string())?;
        let c = if pad == 2 {
            0
        } else {
            b64_val(chunk[2]).ok_or_else(|| "invalid base64 character".to_string())?
        };
        let d = if pad >= 1 {
            0
        } else {
            b64_val(chunk[3]).ok_or_else(|| "invalid base64 character".to_string())?
        };
        let triple = (u32::from(a) << 18) | (u32::from(b) << 12) | (u32::from(c) << 6) | u32::from(d);
        out.push(((triple >> 16) & 0xFF) as u8);
        if pad < 2 {
            out.push(((triple >> 8) & 0xFF) as u8);
        }
        if pad == 0 {
            out.push((triple & 0xFF) as u8);
        }
    }
    Ok(out)
}

fn b64_val(b: u8) -> Option<u8> {
    match b {
        b'A'..=b'Z' => Some(b - b'A'),
        b'a'..=b'z' => Some(b - b'a' + 26),
        b'0'..=b'9' => Some(b - b'0' + 52),
        b'+' => Some(62),
        b'/' => Some(63),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, Read};
    use std::net::TcpListener;
    use std::thread;

    fn encode_hex(text: &str) -> String {
        use std::fmt::Write as _;
        let mut s = String::with_capacity(text.len() * 2);
        for b in text.as_bytes() {
            let _ = write!(s, "{b:02x}");
        }
        s
    }

    fn encode_base64(bytes: &[u8]) -> String {
        const TABLE: &[u8; 64] =
            b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
        let mut out = String::new();
        for chunk in bytes.chunks(3) {
            let b0 = chunk[0];
            let b1 = *chunk.get(1).unwrap_or(&0);
            let b2 = *chunk.get(2).unwrap_or(&0);
            let triple = (u32::from(b0) << 16) | (u32::from(b1) << 8) | u32::from(b2);
            out.push(TABLE[((triple >> 18) & 0x3F) as usize] as char);
            out.push(TABLE[((triple >> 12) & 0x3F) as usize] as char);
            out.push(if chunk.len() > 1 {
                TABLE[((triple >> 6) & 0x3F) as usize] as char
            } else {
                '='
            });
            out.push(if chunk.len() > 2 {
                TABLE[(triple & 0x3F) as usize] as char
            } else {
                '='
            });
        }
        out
    }

    fn sample_snapshot() -> String {
        let agnes = encode_hex("Agnes Crumplebottom");
        let mortimer = encode_hex("Mortimer Goth");
        let sim1 = format!("(101;{agnes};1;2;3;~;0;0;0;0;0;0)");
        let sim2 = format!("(202;{mortimer};1;2;3;1;0;0;0;0;0;0)");
        format!("(10;Sunset Valley;1;0;[{sim1},{sim2}];0)")
    }

    #[test]
    fn numeric_choices_must_still_exist_and_be_claimable() {
        let sims = parse_full_snapshot_sims(&sample_snapshot()).unwrap();
        assert_eq!(resolve_sim_selection(&sims, "00101", 2).unwrap(), sims[0]);
        assert_eq!(resolve_sim_selection(&sims, "202", 1).unwrap(), sims[1]);
        assert!(resolve_sim_selection(&sims, "202", 2).unwrap_err().contains("claimed by player 1"));
        assert!(resolve_sim_selection(&sims, "303", 2).unwrap_err().contains("Refresh Sims"));
        assert!(resolve_sim_selection(&sims, "18446744073709551616", 2).is_err());
    }

    #[test]
    fn queries_inline_full_snapshot_over_loopback_tcp() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let snap = sample_snapshot();

        let srv = thread::spawn(move || {
            let (mut conn, _) = listener.accept().unwrap();
            let mut reader = BufReader::new(conn.try_clone().unwrap());
            let mut hello = String::new();
            reader.read_line(&mut hello).unwrap();
            assert_eq!(hello, "HELLO|1|ring=1,wfs=1,role=client\n");
            conn.write_all(b"WELCOME|1|2|line\n").unwrap();

            let mut cmd = String::new();
            reader.read_line(&mut cmd).unwrap();
            assert_eq!(cmd, "CMD|1|RequestSnapshot|1|2|~\n");
            let frame = format!("EV|1|10|0|FullSnapshot|{snap}\n");
            conn.write_all(frame.as_bytes()).unwrap();
            conn.flush().unwrap();
        });

        let sims = query_server_sims(&addr.to_string(), 2, Duration::from_secs(5))
            .expect("query inline sims");
        srv.join().unwrap();
        assert_eq!(sims.len(), 2);
        assert_eq!(sims[0].name, "Agnes Crumplebottom");
        assert_eq!(sims[0].owner, None);
        assert_eq!(sims[1].name, "Mortimer Goth");
        assert_eq!(sims[1].owner.as_deref(), Some("1"));

        let chosen = resolve_sim_selection(&sims, "Agnes", 2).expect("resolve Agnes");
        assert_eq!(chosen.id, "101");
        assert!(resolve_sim_selection(&sims, "Mortimer", 2).is_err());
    }

    #[test]
    fn reassembles_multi_chunk_bulk_snapshot_and_handles_errors() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let addr = listener.local_addr().unwrap();
        let snap = sample_snapshot();
        let bytes = snap.as_bytes();
        let mid = bytes.len() / 2;
        let c0 = encode_base64(&bytes[..mid]);
        let c1 = encode_base64(&bytes[mid..]);

        let srv = thread::spawn(move || {
            let (mut conn, _) = listener.accept().unwrap();
            let mut buf = [0u8; 256];
            let _ = conn.read(&mut buf);
            conn.write_all(b"WELCOME|1|2|line\n").unwrap();
            let _ = conn.read(&mut buf);
            conn.write_all(b"EVT|1|10|0|FullSnapshot|b42\n").unwrap();
            conn.write_all(format!("BULK|42|0|2|{c0}\n").as_bytes())
                .unwrap();
            conn.write_all(format!("BULK|42|1|2|{c1}\n").as_bytes())
                .unwrap();
            conn.flush().unwrap();
        });

        let sims = query_server_sims(&addr.to_string(), 2, Duration::from_secs(5))
            .expect("query bulk sims");
        srv.join().unwrap();
        assert_eq!(sims.len(), 2);
        assert_eq!(sims[1].id, "202");

        // Error frame test
        let err_listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let err_addr = err_listener.local_addr().unwrap();
        let msg_hex = encode_hex("not ready");
        let err_srv = thread::spawn(move || {
            let (mut conn, _) = err_listener.accept().unwrap();
            let mut buf = [0u8; 256];
            let _ = conn.read(&mut buf);
            conn.write_all(b"WELCOME|1|2|line\n").unwrap();
            let _ = conn.read(&mut buf);
            conn.write_all(format!("ERR|1|busy|0|{msg_hex}\n").as_bytes())
                .unwrap();
            conn.flush().unwrap();
        });
        let err = query_server_sims(&err_addr.to_string(), 2, Duration::from_secs(5)).unwrap_err();
        err_srv.join().unwrap();
        assert!(err.contains("not ready"));
    }
}

#![forbid(unsafe_code)]

use std::io::{BufRead, BufReader, ErrorKind, Write};
use std::net::TcpStream;
use std::sync::atomic::{AtomicU32, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use crate::json::{parse_json, JsonValue};
use crate::wire::SimInfo;

// The JSON server sends a full world snapshot, including objects outside the roster.
const MAX_SNAPSHOT_LINE_BYTES: usize = 32 * 1024 * 1024;

fn command_id() -> String {
    static NEXT: AtomicU32 = AtomicU32::new(0);
    let micros = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_micros() as u64;
    let serial = NEXT.fetch_add(1, Ordering::Relaxed);
    format!(
        "{:08x}-{:04x}-{:04x}-{:04x}-{:04x}{serial:08x}",
        std::process::id(),
        micros >> 48,
        (micros >> 32) as u16,
        (micros >> 16) as u16,
        micros as u16
    )
}

/// Bound both message size and the total time spent across successive native reads.
pub(crate) fn read_roster_line(
    reader: &mut BufReader<TcpStream>,
    deadline: Instant,
    limit: usize,
) -> Result<Option<String>, String> {
    let mut data = Vec::new();
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            return Err("Timed out waiting for the host's Sim list.".to_string());
        }
        reader
            .get_ref()
            .set_read_timeout(Some(remaining))
            .map_err(|e| e.to_string())?;
        let buf = reader.fill_buf().map_err(|e| match e.kind() {
            ErrorKind::TimedOut | ErrorKind::WouldBlock => {
                "Timed out waiting for the host's Sim list.".to_string()
            }
            _ => format!("Could not read the host's Sim list: {e}"),
        })?;
        if buf.is_empty() {
            return if data.is_empty() {
                Ok(None)
            } else {
                Err("The host closed partway through its roster response.".to_string())
            };
        }
        let newline = buf.iter().position(|&b| b == b'\n');
        let count = newline.unwrap_or(buf.len());
        if count > limit - data.len() {
            return Err("The host's roster response exceeded the size limit.".to_string());
        }
        data.extend_from_slice(&buf[..count]);
        reader.consume(count + usize::from(newline.is_some()));
        if newline.is_some() {
            if data.last() == Some(&b'\r') {
                data.pop();
            }
            return String::from_utf8(data)
                .map(Some)
                .map_err(|_| "The host sent invalid UTF-8 in its roster response.".to_string());
        }
    }
}

fn parse_sims(event: &JsonValue) -> Result<Vec<SimInfo>, String> {
    let sims = event
        .get("snapshot")
        .and_then(|s| s.get("sims"))
        .and_then(JsonValue::as_array)
        .ok_or("The host's snapshot is missing its Sim list.")?;
    sims.iter()
        .map(|sim| {
            // Object IDs are opaque uint64 tokens. Floating-point conversions lose valid IDs.
            let id = match sim.get("objectId") {
                Some(JsonValue::Int(id)) if *id >= 0 => (*id as u64).to_string(),
                Some(JsonValue::Uint(id)) => id.to_string(),
                _ => {
                    return Err("A Sim in the host's snapshot has an invalid object ID.".to_string())
                }
            };
            let name = sim
                .get("name")
                .and_then(JsonValue::as_str)
                .ok_or("A Sim in the host's snapshot is missing its name.")?;
            let owner = match sim.get("owningPlayerId") {
                None | Some(JsonValue::Null) => None,
                Some(JsonValue::Int(n)) if (0..=i64::from(i32::MAX)).contains(n) => {
                    Some(n.to_string())
                }
                _ => {
                    return Err(
                        "A Sim in the host's snapshot has an invalid player slot.".to_string()
                    )
                }
            };
            Ok(SimInfo {
                id,
                name: name.to_string(),
                owner,
            })
        })
        .collect()
}

/// Snapshot lookup is allowed on an unjoined C# connection. Joining would acquire a player lease.
pub(crate) fn query_json_server_sims(
    reader: &mut BufReader<TcpStream>,
    writer: &mut TcpStream,
    player_id: u8,
    timeout: Duration,
) -> Result<Vec<SimInfo>, String> {
    let deadline = Instant::now()
        .checked_add(timeout)
        .ok_or("Invalid roster timeout.")?;
    let id = command_id();
    writer
        .set_write_timeout(Some(timeout))
        .map_err(|e| e.to_string())?;
    let command = format!(
        r#"{{"$type":"request_snapshot","commandId":"{id}","playerId":{player_id},"sinceTick":null}}"#
    );
    writeln!(writer, "{command}")
        .and_then(|()| writer.flush())
        .map_err(|e| format!("Could not request the host's Sim list: {e}"))?;
    let mut accepted = false;
    while let Some(line) = read_roster_line(reader, deadline, MAX_SNAPSHOT_LINE_BYTES)? {
        let event = parse_json(&line).map_err(|e| format!("Invalid JSON roster response: {e}"))?;
        let our_id = event
            .get("commandId")
            .and_then(JsonValue::as_str)
            .is_some_and(|s| s.eq_ignore_ascii_case(&id));
        match event.get("$type").and_then(JsonValue::as_str) {
            Some("command_accepted") if our_id => accepted = true,
            Some("command_rejected") if our_id => {
                let reason = event
                    .get("reason")
                    .and_then(JsonValue::as_str)
                    .unwrap_or("request rejected");
                return Err(format!("The host refused the Sim list: {reason}"));
            }
            // Production sends the accepted command ID first. The following full snapshot is a
            // private response on this connection and has no commandId of its own.
            Some("full_snapshot") if accepted => return parse_sims(&event),
            Some("server_error") => {
                let reason = event
                    .get("message")
                    .and_then(JsonValue::as_str)
                    .unwrap_or("unknown error");
                return Err(format!("The host could not provide its Sim list: {reason}"));
            }
            _ => {}
        }
    }
    Err("The host disconnected before sending the Sim list.".to_string())
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{net::TcpListener, thread};

    fn query(
        reply: impl FnOnce(&mut TcpStream, &str) + Send + 'static,
    ) -> Result<Vec<SimInfo>, String> {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = listener.local_addr().unwrap();
        let host = thread::spawn(move || {
            let (mut socket, _) = listener.accept().unwrap();
            let mut command = String::new();
            BufReader::new(&socket).read_line(&mut command).unwrap();
            let command = parse_json(&command).unwrap();
            assert_eq!(
                command.get("$type").unwrap().as_str(),
                Some("request_snapshot")
            );
            assert_eq!(command.get("playerId").unwrap().as_i64(), Some(2));
            let id = command.get("commandId").unwrap().as_str().unwrap();
            assert_eq!(id.len(), 36);
            reply(&mut socket, id);
        });
        let mut socket = TcpStream::connect(address).unwrap();
        let mut reader = BufReader::new(socket.try_clone().unwrap());
        let result = query_json_server_sims(&mut reader, &mut socket, 2, Duration::from_secs(2));
        host.join().unwrap();
        result
    }

    #[test]
    fn correlates_snapshot_and_preserves_adjacent_large_ids_and_ownership() {
        let sims = query(|socket, id| {
            writeln!(socket, r#"{{"$type":"command_accepted","commandId":"00000000-0000-0000-0000-000000000000"}}"#).unwrap();
            writeln!(socket, r#"{{"$type":"full_snapshot","snapshot":{{"sims":[]}}}}"#).unwrap();
            writeln!(socket, r#"{{"$type":"command_accepted","commandId":"{id}"}}"#).unwrap();
            writeln!(socket, r#"{{"$type":"full_snapshot","snapshot":{{"sims":[{{"objectId":18031287978496800304,"name":"Jennifer","owningPlayerId":2}},{{"objectId":18031287978496800305,"name":"Pablo"}}]}}}}"#).unwrap();
        }).unwrap();
        assert_eq!(sims[0].id, "18031287978496800304");
        assert_eq!(sims[1].id, "18031287978496800305");
        assert_eq!(sims[0].owner.as_deref(), Some("2"));
        assert_eq!(sims[1].owner, None);
    }

    #[test]
    fn rejects_inexact_id_and_malformed_owner() {
        for row in [
            r#"{"objectId":18446744073709551616,"name":"A"}"#,
            r#"{"objectId":1.2,"name":"A"}"#,
            r#"{"objectId":1,"name":"A","owningPlayerId":"invalid"}"#,
        ] {
            let event = parse_json(&format!(r#"{{"snapshot":{{"sims":[{row}]}}}}"#)).unwrap();
            assert!(parse_sims(&event).is_err());
        }
    }

    #[test]
    fn reports_matching_rejection() {
        assert!(query(|s, id| writeln!(
            s,
            r#"{{"$type":"command_rejected","commandId":"{id}","reason":"world is loading"}}"#
        )
        .unwrap())
        .unwrap_err()
        .contains("world is loading"));
    }

    #[test]
    fn bounds_frame_before_reading_an_unterminated_line() {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        let mut socket = TcpStream::connect(listener.local_addr().unwrap()).unwrap();
        let (peer, _) = listener.accept().unwrap();
        socket.write_all(b"123456789").unwrap();
        let mut reader = BufReader::with_capacity(2, peer);
        assert!(
            read_roster_line(&mut reader, Instant::now() + Duration::from_secs(1), 8)
                .unwrap_err()
                .contains("size limit")
        );
    }
}

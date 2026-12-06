#![forbid(unsafe_code)]
//! Public protocol v2 `RequestEntityBaseline` on the wire: a v1 session keeps the v1 verb set, a v2
//! session is welcomed as v2, and with `--entity-baseline` off the verb is refused by name.

#[allow(dead_code)]
mod common;

use std::io::{BufRead, BufReader, Write};
use std::net::TcpStream;
use std::time::Duration;

use simlink_headless_server::messages as m;

fn exchange(reader: &mut BufReader<TcpStream>, line: &str) -> String {
    writeln!(reader.get_mut(), "{line}").unwrap();
    loop {
        let mut reply = String::new();
        assert_ne!(reader.read_line(&mut reply).unwrap(), 0, "closed after {line}");
        let reply = reply.trim_end().to_owned();
        if !reply.starts_with("EV|") { return reply; }
    }
}

fn peer(server: &simlink_headless_server::serve::RunningServer, version: u64) -> BufReader<TcpStream> {
    let stream = TcpStream::connect(server.local_addr()).unwrap();
    stream.set_read_timeout(Some(Duration::from_secs(10))).unwrap();
    let mut reader = BufReader::new(stream);
    let welcome = exchange(&mut reader, &format!("HELLO|{version}|ring=1,wfs=1,role=client"));
    assert!(welcome.starts_with(&format!("WELCOME|{version}|")), "{welcome}");
    reader
}

#[test]
fn entity_baseline_is_a_v2_verb_and_off_by_default() {
    assert_eq!((m::PUBLIC_PROTOCOL_MIN_VERSION, m::PUBLIC_PROTOCOL_VERSION, m::ENTITY_BASELINE_PROTOCOL_VERSION), (1, 2, 2));
    let server = common::server();
    let mut v2 = peer(&server, 2);
    assert_eq!(exchange(&mut v2, "CMD|1|RequestEntityBaseline|1|7|10"), "ERR|1|NotJoined|RequestEntityBaseline|");
    assert!(exchange(&mut v2, "CMD|2|JoinSession|2|7|61|~").starts_with("ACK|2|JoinSession|"));
    assert_eq!(exchange(&mut v2, "CMD|3|RequestEntityBaseline|3|7|10"),
        format!("ERR|3|NotRun|RequestEntityBaseline|{}", m::hex_encode("entity_baseline_off")));
    for bad in ["CMD|4|RequestEntityBaseline|4|7", "CMD|5|RequestEntityBaseline|5|7|x", "CMD|6|RequestEntityBaseline|6|7|010"] {
        let corr = bad.split('|').nth(1).unwrap();
        assert_eq!(exchange(&mut v2, bad), format!("ERR|{corr}|bad_line|RequestEntityBaseline|"), "{bad}");
    }
    let mut v1 = peer(&server, 1);
    assert!(exchange(&mut v1, "CMD|1|JoinSession|1|8|62|~").starts_with("ACK|1|JoinSession|"));
    assert_eq!(exchange(&mut v1, "CMD|2|RequestEntityBaseline|2|8|10"), "ERR|2|bad_line|RequestEntityBaseline|",
        "a v1 session never had the verb");
}

#![forbid(unsafe_code)]
//! `dbpf_inspect`: cleanroom DBPF v2.0 + TS3 RefPack/QFS validator and
//! aggregate summary CLI. Reports header validity, aggregate record counts,
//! byte totals, index fingerprint, top resource type frequencies, and optional
//! `--world-summary` decoded counts without emitting extracted record strings
//! or user-specific paths.

use std::process::ExitCode;

use sim96_kernel_cleanroom::dbpf::DbpfArchive;
use sim96_kernel_cleanroom::nhd_world::NhdWorldDecoder;

fn main() -> ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mut path: Option<&str> = None;
    let mut verify_all = true;
    let mut world_summary = false;
    let mut top_n = 10usize;

    let mut i = 0usize;
    while i < args.len() {
        match args[i].as_str() {
            "-h" | "--help" => {
                println!(
                    "Usage: dbpf_inspect <archive.nhd|archive.package> [--no-decompress] [--world-summary] [--top <N>]"
                );
                return ExitCode::SUCCESS;
            }
            "--no-decompress" => {
                verify_all = false;
                i += 1;
            }
            "--world-summary" => {
                world_summary = true;
                i += 1;
            }
            "--top" => {
                let Some(val) = args.get(i + 1) else {
                    eprintln!("dbpf_inspect: --top requires a count");
                    return ExitCode::from(1);
                };
                match val.parse::<usize>() {
                    Ok(n) => top_n = n,
                    Err(_) => {
                        eprintln!("dbpf_inspect: invalid --top count");
                        return ExitCode::from(1);
                    }
                }
                i += 2;
            }
            flag if flag.starts_with('-') => {
                eprintln!("dbpf_inspect: unknown flag {flag}");
                return ExitCode::from(1);
            }
            arg => {
                if path.is_some() {
                    eprintln!("dbpf_inspect: expected a single archive path");
                    return ExitCode::from(1);
                }
                path = Some(arg);
                i += 1;
            }
        }
    }

    let Some(archive_path) = path else {
        eprintln!(
            "Usage: dbpf_inspect <archive.nhd|archive.package> [--no-decompress] [--world-summary] [--top <N>]"
        );
        return ExitCode::from(1);
    };

    let bytes = match std::fs::read(archive_path) {
        Ok(b) => b,
        Err(err) => {
            eprintln!("dbpf_inspect: failed to read archive: {err}");
            return ExitCode::from(1);
        }
    };

    let archive = match DbpfArchive::parse(&bytes) {
        Ok(a) => a,
        Err(err) => {
            eprintln!("dbpf_inspect: invalid DBPF archive: {err}");
            return ExitCode::from(2);
        }
    };

    if verify_all {
        if let Err(err) = archive.verify_all_records() {
            eprintln!("dbpf_inspect: RefPack verification failed: {err}");
            return ExitCode::from(2);
        }
    }

    let summary = archive.summary();
    println!(
        "dbpf_valid=true version={}.{} entries={} compressed={} raw={} compressed_bytes={} uncompressed_bytes={} verified_decompress={} index_fingerprint={:016x}",
        summary.major_version,
        summary.minor_version,
        summary.entry_count,
        summary.compressed_count,
        summary.raw_count,
        summary.total_compressed_bytes,
        summary.total_uncompressed_bytes,
        verify_all,
        summary.index_fingerprint,
    );

    if world_summary {
        let snapshot = match NhdWorldDecoder::decode(&archive) {
            Ok(s) => s,
            Err(err) => {
                eprintln!("dbpf_inspect: NHD world decode failed: {err}");
                return ExitCode::from(2);
            }
        };
        let spatial = match snapshot.to_spatial_store() {
            Ok(s) => s,
            Err(err) => {
                eprintln!("dbpf_inspect: spatial projection failed: {err}");
                return ExitCode::from(2);
            }
        };
        let (declared_lots, res_lots, com_lots, households, world_w, world_d) =
            match &snapshot.world_grid {
                Some(g) => (
                    g.declared_lot_count,
                    g.residential_lot_count,
                    g.commercial_lot_count,
                    g.household_count,
                    g.world_width,
                    g.world_depth,
                ),
                None => (0, 0, 0, 0, 0, 0),
            };
        let spatial_cells: usize = spatial.lots.values().map(|lot| lot.cells.len()).sum();
        println!(
            "world_summary lots={} declared_lots={} residential_lots={} commercial_lots={} households={} world_dims={}x{} total_rooms={} object_layers={} layer_objects={} world_index_objects={} script_objects={} sim_descriptions={} door_states={} decoded_records={} unrecognized_records={} nhd_fingerprint={:016x} spatial_lots={} spatial_cells={} spatial_hash={:016x}",
            snapshot.lots.len(),
            declared_lots,
            res_lots,
            com_lots,
            households,
            world_w,
            world_d,
            snapshot.total_room_count(),
            snapshot.layers.len(),
            snapshot.total_layer_object_count(),
            snapshot.world_object_index.len(),
            snapshot.script_object_count,
            snapshot.sim_description_ids.len(),
            snapshot.door_portal_state_count,
            snapshot.decoded_record_count,
            snapshot.unrecognized_record_count,
            snapshot.fingerprint,
            spatial.lots.len(),
            spatial_cells,
            spatial.fingerprint(),
        );
    }

    if top_n > 0 && !summary.type_counts.is_empty() {
        let mut by_count: Vec<(u32, usize)> =
            summary.type_counts.iter().map(|(&t, &c)| (t, c)).collect();
        by_count.sort_by(|a, b| b.1.cmp(&a.1).then_with(|| a.0.cmp(&b.0)));
        for (type_id, count) in by_count.into_iter().take(top_n) {
            println!("type={type_id:#010x} count={count}");
        }
    }

    ExitCode::SUCCESS
}

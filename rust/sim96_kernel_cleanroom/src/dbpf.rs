#![forbid(unsafe_code)]
//! Cleanroom DBPF v2.0 container parser and TS3 RefPack/QFS decoder.
//!
//! Container invariants:
//! - 96-byte DBPF v2.0 header (`"DBPF"` magic, `major == 2`, `minor` in `0..=1`,
//!   `index_entry_count` at `0x24`, `index_size` at `0x2C`, `index_version` at
//!   `0x3C`, `index_offset` at `0x40`).
//! - 32-byte index entries `(type_id, group_id, instance_id: u64, offset,
//!   csize_with_flag, usize_bytes, compressed_flag, flags)` with optional
//!   4-byte index-flags prefix (`0..=7`) hoisting constant IDs.
//! - RefPack/QFS decompression: `[flags, 0xFB, 3B BE usize (4B if flags&1)]`
//!   header, 2B/3B/4B overlapping copy ops, `0xE0..=0xFB` 4-byte-aligned
//!   literal runs, and length-driven `0xFC..=0xFF` 0..3 trailing literals with
//!   no premature stop-code termination.
//! - Fail-closed bounds: checked arithmetic everywhere, capped index count and
//!   per-record decompressed byte budget, and exact uncompressed length checks.

use std::collections::BTreeMap;
use std::fmt;

/// Magic header bytes for DBPF containers.
pub const DBPF_MAGIC: &[u8; 4] = b"DBPF";
/// Fixed DBPF v2.0 header size in bytes.
pub const DBPF_HEADER_SIZE: usize = 96;
/// Size of one unhoisted DBPF v2.0 index entry in bytes.
pub const DBPF_INDEX_ENTRY_SIZE: usize = 32;
/// Compression flag indicating uncompressed storage.
pub const COMPRESSED_FLAG_NONE: u16 = 0x0000;
/// Compression flag indicating TS3 RefPack/QFS storage.
pub const COMPRESSED_FLAG_REFPACK: u16 = 0xFFFF;
/// Bit 31 mask on `csize_with_flag`.
pub const CSIZE_MASK: u32 = 0x7FFF_FFFF;

/// Hard upper bound on index entries accepted in a single archive.
pub const MAX_INDEX_ENTRIES: usize = 250_000;
/// Hard anti-zip-bomb cap on a single decompressed record (64 MiB).
pub const MAX_DECOMPRESSED_RECORD_BYTES: usize = 64 * 1024 * 1024;

const FNV_OFFSET: u64 = 0xCBF2_9CE4_8422_2325;
const FNV_PRIME: u64 = 0x0000_0100_0000_01B3;

/// Structured errors returned by the DBPF v2.0 parser and RefPack decoder.
#[derive(Clone, Debug, PartialEq, Eq)]
pub enum DbpfError {
    /// Archive is shorter than the 96-byte DBPF header.
    HeaderTooShort { actual: usize },
    /// Header magic is not `"DBPF"`.
    BadMagic,
    /// DBPF container version is not v2.0 or v2.1.
    UnsupportedVersion { major: u32, minor: u32 },
    /// Declared index entry count exceeds [`MAX_INDEX_ENTRIES`].
    IndexCountExceeded { count: u32, max: usize },
    /// Index table offset/size overflows or falls outside archive bounds.
    InvalidIndexBounds,
    /// Index header prefix flags or entry stride do not match `index_size`.
    InvalidIndexHeader { flags: u32, index_size: u32 },
    /// Entry offset/size overflows, falls inside header/index, or exceeds archive bounds.
    EntryOutOfBounds { index: usize },
    /// Entry index is out of range.
    EntryIndexOutOfRange { index: usize, count: usize },
    /// Entry compression flag is neither `0x0000` nor `0xFFFF`.
    UnsupportedCompressionFlag { index: usize, flag: u16 },
    /// Record decompressed size exceeds [`MAX_DECOMPRESSED_RECORD_BYTES`].
    DecompressedSizeLimitExceeded { size: usize, max: usize },
    /// RefPack header is missing or has an unrecognized signature.
    InvalidRefPackHeader,
    /// RefPack stream ended before consuming an opcode's operands or literals.
    TruncatedRefPackStream,
    /// RefPack copy op attempted to read before the start of the output buffer.
    InvalidBackReference,
    /// RefPack output attempted to exceed the declared uncompressed size.
    DecompressedSizeOverflow { limit: usize },
    /// Decompressed byte length does not match header or index `usize_bytes`.
    UncompressedSizeMismatch { expected: usize, actual: usize },
}

impl fmt::Display for DbpfError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        match self {
            Self::HeaderTooShort { actual } => {
                write!(f, "DBPF header too short ({actual} < {DBPF_HEADER_SIZE})")
            }
            Self::BadMagic => f.write_str("invalid DBPF magic (expected 'DBPF')"),
            Self::UnsupportedVersion { major, minor } => {
                write!(f, "unsupported DBPF version {major}.{minor} (expected 2.0 or 2.1)")
            }
            Self::IndexCountExceeded { count, max } => {
                write!(f, "DBPF index count {count} exceeds cap {max}")
            }
            Self::InvalidIndexBounds => f.write_str("DBPF index offset/size out of bounds"),
            Self::InvalidIndexHeader { flags, index_size } => write!(
                f,
                "DBPF index header mismatch (flags={flags:#x}, index_size={index_size})"
            ),
            Self::EntryOutOfBounds { index } => {
                write!(f, "DBPF entry {index} payload overlaps metadata or exceeds file bounds")
            }
            Self::EntryIndexOutOfRange { index, count } => {
                write!(f, "DBPF entry index {index} out of range (count={count})")
            }
            Self::UnsupportedCompressionFlag { index, flag } => {
                write!(f, "DBPF entry {index} has unsupported compression flag {flag:#06x}")
            }
            Self::DecompressedSizeLimitExceeded { size, max } => {
                write!(f, "record decompressed size {size} exceeds anti-zip-bomb cap {max}")
            }
            Self::InvalidRefPackHeader => f.write_str("invalid RefPack/QFS record header"),
            Self::TruncatedRefPackStream => f.write_str("truncated RefPack/QFS stream"),
            Self::InvalidBackReference => f.write_str("RefPack/QFS copy back-reference underflow"),
            Self::DecompressedSizeOverflow { limit } => {
                write!(f, "RefPack/QFS output exceeded declared size limit {limit}")
            }
            Self::UncompressedSizeMismatch { expected, actual } => write!(
                f,
                "uncompressed size mismatch (expected {expected} bytes, got {actual})"
            ),
        }
    }
}

impl std::error::Error for DbpfError {}

/// Parsed 96-byte DBPF v2.0 header.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DbpfHeader {
    pub major_version: u32,
    pub minor_version: u32,
    pub index_entry_count: u32,
    pub index_size: u32,
    pub index_version: u32,
    pub index_offset: u32,
}

/// Parsed 32-byte DBPF v2.0 index entry.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct DbpfIndexEntry {
    pub type_id: u32,
    pub group_id: u32,
    pub instance_id: u64,
    pub offset: u32,
    pub csize_with_flag: u32,
    pub usize_bytes: u32,
    pub compressed_flag: u16,
    pub flags: u16,
}

impl DbpfIndexEntry {
    /// Stored payload byte length on disk (bit 31 masked out).
    #[must_use]
    pub const fn compressed_size(&self) -> u32 {
        self.csize_with_flag & CSIZE_MASK
    }

    /// Whether this entry is RefPack-compressed.
    #[must_use]
    pub const fn is_compressed(&self) -> bool {
        self.compressed_flag == COMPRESSED_FLAG_REFPACK
    }
}

/// Aggregate summary of a validated DBPF v2.0 container.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DbpfSummary {
    pub major_version: u32,
    pub minor_version: u32,
    pub entry_count: usize,
    pub compressed_count: usize,
    pub raw_count: usize,
    pub total_compressed_bytes: u64,
    pub total_uncompressed_bytes: u64,
    pub type_counts: BTreeMap<u32, usize>,
    pub index_fingerprint: u64,
}

/// Borrowed view over a validated DBPF v2.0 archive.
#[derive(Clone, Debug)]
pub struct DbpfArchive<'a> {
    data: &'a [u8],
    header: DbpfHeader,
    entries: Vec<DbpfIndexEntry>,
}

fn read_u32_le(data: &[u8], offset: usize) -> Option<u32> {
    let slice = data.get(offset..offset.checked_add(4)?)?;
    Some(u32::from_le_bytes([slice[0], slice[1], slice[2], slice[3]]))
}

fn read_u16_le(data: &[u8], offset: usize) -> Option<u16> {
    let slice = data.get(offset..offset.checked_add(2)?)?;
    Some(u16::from_le_bytes([slice[0], slice[1]]))
}

fn fnv1a_step(hash: &mut u64, bytes: &[u8]) {
    for &b in bytes {
        *hash ^= u64::from(b);
        *hash = hash.wrapping_mul(FNV_PRIME);
    }
}

impl<'a> DbpfArchive<'a> {
    /// Parse and bounds-validate a DBPF v2.0 archive from raw bytes.
    pub fn parse(data: &'a [u8]) -> Result<Self, DbpfError> {
        if data.len() < DBPF_HEADER_SIZE {
            return Err(DbpfError::HeaderTooShort { actual: data.len() });
        }
        if &data[0..4] != DBPF_MAGIC {
            return Err(DbpfError::BadMagic);
        }

        let major_version = read_u32_le(data, 0x04).ok_or(DbpfError::HeaderTooShort { actual: data.len() })?;
        let minor_version = read_u32_le(data, 0x08).ok_or(DbpfError::HeaderTooShort { actual: data.len() })?;
        if major_version != 2 || minor_version > 1 {
            return Err(DbpfError::UnsupportedVersion {
                major: major_version,
                minor: minor_version,
            });
        }

        let index_entry_count = read_u32_le(data, 0x24).ok_or(DbpfError::InvalidIndexBounds)?;
        let index_size = read_u32_le(data, 0x2C).ok_or(DbpfError::InvalidIndexBounds)?;
        let index_version = read_u32_le(data, 0x3C).ok_or(DbpfError::InvalidIndexBounds)?;
        let index_offset = read_u32_le(data, 0x40).ok_or(DbpfError::InvalidIndexBounds)?;

        let count = usize::try_from(index_entry_count).map_err(|_| DbpfError::IndexCountExceeded {
            count: index_entry_count,
            max: MAX_INDEX_ENTRIES,
        })?;
        if count > MAX_INDEX_ENTRIES {
            return Err(DbpfError::IndexCountExceeded {
                count: index_entry_count,
                max: MAX_INDEX_ENTRIES,
            });
        }

        let header = DbpfHeader {
            major_version,
            minor_version,
            index_entry_count,
            index_size,
            index_version,
            index_offset,
        };

        if count == 0 && index_size == 0 {
            return Ok(Self {
                data,
                header,
                entries: Vec::new(),
            });
        }

        let idx_off = usize::try_from(index_offset).map_err(|_| DbpfError::InvalidIndexBounds)?;
        let idx_sz = usize::try_from(index_size).map_err(|_| DbpfError::InvalidIndexBounds)?;
        let idx_end = idx_off.checked_add(idx_sz).ok_or(DbpfError::InvalidIndexBounds)?;
        if idx_off < DBPF_HEADER_SIZE || idx_end > data.len() {
            return Err(DbpfError::InvalidIndexBounds);
        }

        let index_slice = &data[idx_off..idx_end];
        let direct_size = count.checked_mul(DBPF_INDEX_ENTRY_SIZE);

        let (shared_type, shared_group, shared_ihi, entries_slice, entry_stride) =
            if direct_size == Some(idx_sz) {
                (None, None, None, index_slice, DBPF_INDEX_ENTRY_SIZE)
            } else {
                let flags = read_u32_le(index_slice, 0)
                    .ok_or(DbpfError::InvalidIndexHeader { flags: 0, index_size })?;
                if flags & !0x07 != 0 {
                    return Err(DbpfError::InvalidIndexHeader { flags, index_size });
                }
                let mut cursor = 4usize;
                let st = if flags & 0x01 != 0 {
                    let v = read_u32_le(index_slice, cursor)
                        .ok_or(DbpfError::InvalidIndexHeader { flags, index_size })?;
                    cursor += 4;
                    Some(v)
                } else {
                    None
                };
                let sg = if flags & 0x02 != 0 {
                    let v = read_u32_le(index_slice, cursor)
                        .ok_or(DbpfError::InvalidIndexHeader { flags, index_size })?;
                    cursor += 4;
                    Some(v)
                } else {
                    None
                };
                let si = if flags & 0x04 != 0 {
                    let v = read_u32_le(index_slice, cursor)
                        .ok_or(DbpfError::InvalidIndexHeader { flags, index_size })?;
                    cursor += 4;
                    Some(v)
                } else {
                    None
                };
                let omitted = usize::from(st.is_some())
                    + usize::from(sg.is_some())
                    + usize::from(si.is_some());
                let stride = DBPF_INDEX_ENTRY_SIZE - omitted * 4;
                let expected = count
                    .checked_mul(stride)
                    .and_then(|n| n.checked_add(cursor));
                if expected != Some(idx_sz) {
                    return Err(DbpfError::InvalidIndexHeader { flags, index_size });
                }
                (st, sg, si, &index_slice[cursor..], stride)
            };

        let mut entries = Vec::with_capacity(count);
        for idx in 0..count {
            let entry_bytes = &entries_slice[idx * entry_stride..(idx + 1) * entry_stride];
            let mut pos = 0usize;
            let type_id = match shared_type {
                Some(v) => v,
                None => {
                    let v = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
                    pos += 4;
                    v
                }
            };
            let group_id = match shared_group {
                Some(v) => v,
                None => {
                    let v = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
                    pos += 4;
                    v
                }
            };
            let instance_hi = match shared_ihi {
                Some(v) => v,
                None => {
                    let v = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
                    pos += 4;
                    v
                }
            };
            let instance_lo = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
            pos += 4;
            let offset = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
            pos += 4;
            let csize_with_flag = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
            pos += 4;
            let usize_bytes = read_u32_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
            pos += 4;
            let compressed_flag = read_u16_le(entry_bytes, pos).ok_or(DbpfError::InvalidIndexBounds)?;
            let flags = read_u16_le(entry_bytes, pos + 2).ok_or(DbpfError::InvalidIndexBounds)?;

            if compressed_flag != COMPRESSED_FLAG_NONE && compressed_flag != COMPRESSED_FLAG_REFPACK
            {
                return Err(DbpfError::UnsupportedCompressionFlag {
                    index: idx,
                    flag: compressed_flag,
                });
            }

            let csz = usize::try_from(csize_with_flag & CSIZE_MASK)
                .map_err(|_| DbpfError::EntryOutOfBounds { index: idx })?;
            let usz = usize::try_from(usize_bytes).map_err(|_| {
                DbpfError::DecompressedSizeLimitExceeded {
                    size: usize::MAX,
                    max: MAX_DECOMPRESSED_RECORD_BYTES,
                }
            })?;
            if usz > MAX_DECOMPRESSED_RECORD_BYTES {
                return Err(DbpfError::DecompressedSizeLimitExceeded {
                    size: usz,
                    max: MAX_DECOMPRESSED_RECORD_BYTES,
                });
            }
            if compressed_flag == COMPRESSED_FLAG_NONE && csz != usz {
                return Err(DbpfError::UncompressedSizeMismatch {
                    expected: usz,
                    actual: csz,
                });
            }

            let off = usize::try_from(offset).map_err(|_| DbpfError::EntryOutOfBounds { index: idx })?;
            let end = off
                .checked_add(csz)
                .ok_or(DbpfError::EntryOutOfBounds { index: idx })?;
            if end > data.len() {
                return Err(DbpfError::EntryOutOfBounds { index: idx });
            }
            if csz > 0 && (off < DBPF_HEADER_SIZE || (off < idx_end && end > idx_off)) {
                return Err(DbpfError::EntryOutOfBounds { index: idx });
            }

            entries.push(DbpfIndexEntry {
                type_id,
                group_id,
                instance_id: (u64::from(instance_hi) << 32) | u64::from(instance_lo),
                offset,
                csize_with_flag,
                usize_bytes,
                compressed_flag,
                flags,
            });
        }

        Ok(Self {
            data,
            header,
            entries,
        })
    }

    /// Parsed DBPF v2.0 header.
    #[must_use]
    pub const fn header(&self) -> &DbpfHeader {
        &self.header
    }

    /// All parsed index entries.
    #[must_use]
    pub fn entries(&self) -> &[DbpfIndexEntry] {
        &self.entries
    }

    /// Raw on-disk slice for an index entry.
    pub fn raw_payload(&self, index: usize) -> Result<&'a [u8], DbpfError> {
        let entry = self.entries.get(index).ok_or(DbpfError::EntryIndexOutOfRange {
            index,
            count: self.entries.len(),
        })?;
        let start = usize::try_from(entry.offset).map_err(|_| DbpfError::EntryOutOfBounds { index })?;
        let len = usize::try_from(entry.compressed_size())
            .map_err(|_| DbpfError::EntryOutOfBounds { index })?;
        let end = start
            .checked_add(len)
            .ok_or(DbpfError::EntryOutOfBounds { index })?;
        self.data
            .get(start..end)
            .ok_or(DbpfError::EntryOutOfBounds { index })
    }

    /// Decompress (or copy if uncompressed) a record at `index`, validating exact size.
    pub fn decompress_entry(&self, index: usize) -> Result<Vec<u8>, DbpfError> {
        let entry = self.entries.get(index).ok_or(DbpfError::EntryIndexOutOfRange {
            index,
            count: self.entries.len(),
        })?;
        let raw = self.raw_payload(index)?;
        let expected_usize = usize::try_from(entry.usize_bytes).map_err(|_| {
            DbpfError::DecompressedSizeLimitExceeded {
                size: usize::MAX,
                max: MAX_DECOMPRESSED_RECORD_BYTES,
            }
        })?;
        if entry.is_compressed() {
            decompress_refpack_record(raw, Some(expected_usize))
        } else {
            if raw.len() != expected_usize {
                return Err(DbpfError::UncompressedSizeMismatch {
                    expected: expected_usize,
                    actual: raw.len(),
                });
            }
            Ok(raw.to_vec())
        }
    }

    /// Verify every entry in the archive decompresses cleanly to its declared `usize_bytes`.
    pub fn verify_all_records(&self) -> Result<(), DbpfError> {
        for idx in 0..self.entries.len() {
            let _ = self.decompress_entry(idx)?;
        }
        Ok(())
    }

    /// Locate the first entry matching `(type_id, group_id, instance_id)`.
    #[must_use]
    pub fn find(&self, type_id: u32, group_id: u32, instance_id: u64) -> Option<(usize, &DbpfIndexEntry)> {
        self.entries.iter().enumerate().find(|(_, e)| {
            e.type_id == type_id && e.group_id == group_id && e.instance_id == instance_id
        })
    }

    /// Iterate over `(index, entry)` pairs matching `type_id` in archive order.
    pub fn entries_of_type(&self, type_id: u32) -> impl Iterator<Item = (usize, &DbpfIndexEntry)> {
        self.entries
            .iter()
            .enumerate()
            .filter(move |(_, e)| e.type_id == type_id)
    }

    /// Locate and decompress the first entry matching `type_id`, if present.
    pub fn decompress_first_of_type(&self, type_id: u32) -> Option<Result<Vec<u8>, DbpfError>> {
        self.entries_of_type(type_id)
            .next()
            .map(|(idx, _)| self.decompress_entry(idx))
    }

    /// Compute an aggregate summary and deterministic FNV-1a 64 index fingerprint.
    #[must_use]
    pub fn summary(&self) -> DbpfSummary {
        let mut compressed_count = 0usize;
        let mut raw_count = 0usize;
        let mut total_compressed_bytes = 0u64;
        let mut total_uncompressed_bytes = 0u64;
        let mut type_counts = BTreeMap::new();
        let mut hash = FNV_OFFSET;

        fnv1a_step(&mut hash, &self.header.major_version.to_le_bytes());
        fnv1a_step(&mut hash, &self.header.minor_version.to_le_bytes());
        fnv1a_step(&mut hash, &self.header.index_entry_count.to_le_bytes());

        for entry in &self.entries {
            if entry.is_compressed() {
                compressed_count += 1;
            } else {
                raw_count += 1;
            }
            total_compressed_bytes =
                total_compressed_bytes.saturating_add(u64::from(entry.compressed_size()));
            total_uncompressed_bytes =
                total_uncompressed_bytes.saturating_add(u64::from(entry.usize_bytes));
            *type_counts.entry(entry.type_id).or_insert(0) += 1;

            fnv1a_step(&mut hash, &entry.type_id.to_le_bytes());
            fnv1a_step(&mut hash, &entry.group_id.to_le_bytes());
            fnv1a_step(&mut hash, &entry.instance_id.to_le_bytes());
            fnv1a_step(&mut hash, &entry.compressed_size().to_le_bytes());
            fnv1a_step(&mut hash, &entry.usize_bytes.to_le_bytes());
            fnv1a_step(&mut hash, &entry.compressed_flag.to_le_bytes());
        }

        DbpfSummary {
            major_version: self.header.major_version,
            minor_version: self.header.minor_version,
            entry_count: self.entries.len(),
            compressed_count,
            raw_count,
            total_compressed_bytes,
            total_uncompressed_bytes,
            type_counts,
            index_fingerprint: hash,
        }
    }
}

/// Parse the 5-byte (or 6-byte when `flags & 1 != 0`) RefPack/QFS record header
/// and decompress the payload, checking exact `expected_usize` if provided.
pub fn decompress_refpack_record(
    record: &[u8],
    expected_usize: Option<usize>,
) -> Result<Vec<u8>, DbpfError> {
    if record.len() < 5 || record[1] != 0xFB {
        return Err(DbpfError::InvalidRefPackHeader);
    }
    let flags = record[0];
    if !matches!(flags & 0xFC, 0x10 | 0x50 | 0x90) || (flags & 0x02 != 0) {
        return Err(DbpfError::InvalidRefPackHeader);
    }

    let (hdr_len, hdr_usize) = if flags & 0x01 != 0 {
        if record.len() < 6 {
            return Err(DbpfError::InvalidRefPackHeader);
        }
        let sz = u32::from_be_bytes([record[2], record[3], record[4], record[5]]);
        let sz = usize::try_from(sz).map_err(|_| DbpfError::DecompressedSizeLimitExceeded {
            size: usize::MAX,
            max: MAX_DECOMPRESSED_RECORD_BYTES,
        })?;
        (6usize, sz)
    } else {
        let sz = (usize::from(record[2]) << 16)
            | (usize::from(record[3]) << 8)
            | usize::from(record[4]);
        (5usize, sz)
    };

    if hdr_usize > MAX_DECOMPRESSED_RECORD_BYTES {
        return Err(DbpfError::DecompressedSizeLimitExceeded {
            size: hdr_usize,
            max: MAX_DECOMPRESSED_RECORD_BYTES,
        });
    }
    if let Some(exp) = expected_usize {
        if exp > MAX_DECOMPRESSED_RECORD_BYTES {
            return Err(DbpfError::DecompressedSizeLimitExceeded {
                size: exp,
                max: MAX_DECOMPRESSED_RECORD_BYTES,
            });
        }
        if hdr_usize != exp {
            return Err(DbpfError::UncompressedSizeMismatch {
                expected: exp,
                actual: hdr_usize,
            });
        }
    }

    let out = decompress_refpack_stream(&record[hdr_len..], hdr_usize)?;
    if out.len() != hdr_usize {
        return Err(DbpfError::UncompressedSizeMismatch {
            expected: hdr_usize,
            actual: out.len(),
        });
    }
    Ok(out)
}

/// Decompress a raw RefPack/QFS opcode stream (after the 5/6-byte header),
/// strictly bounded by `max_out_bytes` (`<= MAX_DECOMPRESSED_RECORD_BYTES`).
pub fn decompress_refpack_stream(
    stream: &[u8],
    max_out_bytes: usize,
) -> Result<Vec<u8>, DbpfError> {
    if max_out_bytes > MAX_DECOMPRESSED_RECORD_BYTES {
        return Err(DbpfError::DecompressedSizeLimitExceeded {
            size: max_out_bytes,
            max: MAX_DECOMPRESSED_RECORD_BYTES,
        });
    }
    let mut out = Vec::with_capacity(max_out_bytes);
    let mut p = 0usize;
    let end = stream.len();

    while p < end {
        let ctrl = stream[p];
        p += 1;
        if ctrl >= 0xFC {
            let plain = usize::from(ctrl & 0x03);
            append_literals(stream, &mut p, plain, &mut out, max_out_bytes)?;
            continue;
        }
        if ctrl >= 0xE0 {
            let plain = (usize::from(ctrl & 0x1F) + 1) * 4;
            append_literals(stream, &mut p, plain, &mut out, max_out_bytes)?;
        } else if ctrl >= 0xC0 {
            let b = take_bytes(stream, &mut p, 3)?;
            let plain = usize::from(ctrl & 0x03);
            let back_off = (usize::from(ctrl & 0x10) << 12)
                | (usize::from(b[0]) << 8)
                | usize::from(b[1]);
            let copy_len = ((usize::from(ctrl & 0x0C) << 6) | usize::from(b[2])) + 5;
            append_literals(stream, &mut p, plain, &mut out, max_out_bytes)?;
            copy_back(&mut out, back_off, copy_len, max_out_bytes)?;
        } else if ctrl >= 0x80 {
            let b = take_bytes(stream, &mut p, 2)?;
            let plain = usize::from((b[0] >> 6) & 0x03);
            let back_off = (usize::from(b[0] & 0x3F) << 8) | usize::from(b[1]);
            let copy_len = usize::from(ctrl & 0x3F) + 4;
            append_literals(stream, &mut p, plain, &mut out, max_out_bytes)?;
            copy_back(&mut out, back_off, copy_len, max_out_bytes)?;
        } else {
            let b = take_bytes(stream, &mut p, 1)?;
            let plain = usize::from(ctrl & 0x03);
            let back_off = (usize::from(ctrl & 0x60) << 3) | usize::from(b[0]);
            let copy_len = usize::from((ctrl & 0x1C) >> 2) + 3;
            append_literals(stream, &mut p, plain, &mut out, max_out_bytes)?;
            copy_back(&mut out, back_off, copy_len, max_out_bytes)?;
        }
    }

    Ok(out)
}

fn take_bytes<'a>(stream: &'a [u8], p: &mut usize, count: usize) -> Result<&'a [u8], DbpfError> {
    let next = p.checked_add(count).ok_or(DbpfError::TruncatedRefPackStream)?;
    let slice = stream.get(*p..next).ok_or(DbpfError::TruncatedRefPackStream)?;
    *p = next;
    Ok(slice)
}

fn append_literals(
    stream: &[u8],
    p: &mut usize,
    plain: usize,
    out: &mut Vec<u8>,
    max_out_bytes: usize,
) -> Result<(), DbpfError> {
    if out
        .len()
        .checked_add(plain)
        .is_none_or(|new_len| new_len > max_out_bytes)
    {
        return Err(DbpfError::DecompressedSizeOverflow {
            limit: max_out_bytes,
        });
    }
    let lit = take_bytes(stream, p, plain)?;
    out.extend_from_slice(lit);
    Ok(())
}

fn copy_back(
    out: &mut Vec<u8>,
    back_off: usize,
    copy_len: usize,
    max_out_bytes: usize,
) -> Result<(), DbpfError> {
    if out
        .len()
        .checked_add(copy_len)
        .is_none_or(|new_len| new_len > max_out_bytes)
    {
        return Err(DbpfError::DecompressedSizeOverflow {
            limit: max_out_bytes,
        });
    }
    let dist = back_off
        .checked_add(1)
        .ok_or(DbpfError::InvalidBackReference)?;
    let start = out
        .len()
        .checked_sub(dist)
        .ok_or(DbpfError::InvalidBackReference)?;
    // Overlapping copies must observe bytes appended earlier in the same run.
    for src in start..start + copy_len {
        let byte = out[src];
        out.push(byte);
    }
    Ok(())
}

/// Encode `raw` into a valid RefPack/QFS record (5-byte or 6-byte header +
/// literal opcodes) for cleanroom synthetic DBPF test construction.
#[must_use]
pub fn encode_refpack_literals_record(raw: &[u8], force_u32_size: bool) -> Vec<u8> {
    let mut out = Vec::with_capacity(raw.len() + 16 + raw.len() / 112);
    if force_u32_size || raw.len() > 0x00FF_FFFF {
        out.push(0x11);
        out.push(0xFB);
        let len_u32 = u32::try_from(raw.len()).expect("record fits u32");
        out.extend_from_slice(&len_u32.to_be_bytes());
    } else {
        out.push(0x10);
        out.push(0xFB);
        let len_u32 = u32::try_from(raw.len()).expect("record fits 24-bit");
        out.push(((len_u32 >> 16) & 0xFF) as u8);
        out.push(((len_u32 >> 8) & 0xFF) as u8);
        out.push((len_u32 & 0xFF) as u8);
    }

    let mut pos = 0usize;
    while raw.len() - pos >= 4 {
        let chunk_quads = ((raw.len() - pos) / 4).min(28);
        let opcode = 0xE0u8 + u8::try_from(chunk_quads - 1).expect("<=27");
        out.push(opcode);
        let bytes = chunk_quads * 4;
        out.extend_from_slice(&raw[pos..pos + bytes]);
        pos += bytes;
    }
    let rem = raw.len() - pos;
    if rem > 0 {
        out.push(0xFCu8 + u8::try_from(rem).expect("rem <= 3"));
        out.extend_from_slice(&raw[pos..]);
    }
    out
}

/// Cleanroom builder for synthetic DBPF v2.0 archives (tests and offline tools).
#[derive(Clone, Debug, Default)]
pub struct DbpfBuilder {
    minor_version: u32,
    records: Vec<BuilderRecord>,
}

#[derive(Clone, Debug)]
struct BuilderRecord {
    type_id: u32,
    group_id: u32,
    instance_id: u64,
    payload: Vec<u8>,
    usize_bytes: u32,
    compressed_flag: u16,
    flags: u16,
}

impl DbpfBuilder {
    /// Create a new DBPF v2.0 builder.
    #[must_use]
    pub fn new() -> Self {
        Self {
            minor_version: 0,
            records: Vec::new(),
        }
    }

    /// Set DBPF minor version (`0` or `1`).
    #[must_use]
    pub fn with_minor_version(mut self, minor_version: u32) -> Self {
        self.minor_version = minor_version;
        self
    }

    /// Append an uncompressed record.
    pub fn add_raw_record(
        &mut self,
        type_id: u32,
        group_id: u32,
        instance_id: u64,
        payload: &[u8],
    ) {
        let len = u32::try_from(payload.len()).expect("record size fits u32");
        self.records.push(BuilderRecord {
            type_id,
            group_id,
            instance_id,
            payload: payload.to_vec(),
            usize_bytes: len,
            compressed_flag: COMPRESSED_FLAG_NONE,
            flags: 0x0001,
        });
    }

    /// Append a RefPack-compressed record from uncompressed `raw` bytes.
    pub fn add_compressed_record(
        &mut self,
        type_id: u32,
        group_id: u32,
        instance_id: u64,
        raw: &[u8],
    ) {
        let encoded = encode_refpack_literals_record(raw, false);
        self.add_prebuilt_compressed_record(type_id, group_id, instance_id, raw.len(), &encoded);
    }

    /// Append a prebuilt RefPack-compressed payload with an explicit uncompressed byte count.
    pub fn add_prebuilt_compressed_record(
        &mut self,
        type_id: u32,
        group_id: u32,
        instance_id: u64,
        usize_bytes: usize,
        encoded_payload: &[u8],
    ) {
        let usz = u32::try_from(usize_bytes).expect("usize fits u32");
        self.records.push(BuilderRecord {
            type_id,
            group_id,
            instance_id,
            payload: encoded_payload.to_vec(),
            usize_bytes: usz,
            compressed_flag: COMPRESSED_FLAG_REFPACK,
            flags: 0x0001,
        });
    }

    /// Serialize to a valid DBPF v2.0 archive with a 4-byte index-flags prefix (`0x0`).
    #[must_use]
    pub fn build(&self) -> Vec<u8> {
        let payload_bytes: usize = self.records.iter().map(|r| r.payload.len()).sum();
        let index_size = 4 + self.records.len() * DBPF_INDEX_ENTRY_SIZE;
        let index_offset = DBPF_HEADER_SIZE + payload_bytes;
        let mut out = vec![0u8; index_offset + index_size];

        out[0..4].copy_from_slice(DBPF_MAGIC);
        out[0x04..0x08].copy_from_slice(&2u32.to_le_bytes());
        out[0x08..0x0C].copy_from_slice(&self.minor_version.to_le_bytes());
        let count_u32 = u32::try_from(self.records.len()).expect("count fits u32");
        out[0x24..0x28].copy_from_slice(&count_u32.to_le_bytes());
        out[0x2C..0x30].copy_from_slice(
            &u32::try_from(index_size).expect("index_size fits u32").to_le_bytes(),
        );
        out[0x3C..0x40].copy_from_slice(&3u32.to_le_bytes());
        out[0x40..0x44].copy_from_slice(
            &u32::try_from(index_offset).expect("index_offset fits u32").to_le_bytes(),
        );

        let mut data_cursor = DBPF_HEADER_SIZE;
        let mut idx_cursor = index_offset + 4;
        for rec in &self.records {
            out[data_cursor..data_cursor + rec.payload.len()].copy_from_slice(&rec.payload);
            let off_u32 = u32::try_from(data_cursor).expect("offset fits u32");
            let csz_u32 = u32::try_from(rec.payload.len()).expect("csize fits u32");
            let csize_with_flag = csz_u32 | 0x8000_0000;
            let instance_hi = (rec.instance_id >> 32) as u32;
            let instance_lo = (rec.instance_id & 0xFFFF_FFFF) as u32;

            out[idx_cursor..idx_cursor + 4].copy_from_slice(&rec.type_id.to_le_bytes());
            out[idx_cursor + 4..idx_cursor + 8].copy_from_slice(&rec.group_id.to_le_bytes());
            out[idx_cursor + 8..idx_cursor + 12].copy_from_slice(&instance_hi.to_le_bytes());
            out[idx_cursor + 12..idx_cursor + 16].copy_from_slice(&instance_lo.to_le_bytes());
            out[idx_cursor + 16..idx_cursor + 20].copy_from_slice(&off_u32.to_le_bytes());
            out[idx_cursor + 20..idx_cursor + 24].copy_from_slice(&csize_with_flag.to_le_bytes());
            out[idx_cursor + 24..idx_cursor + 28].copy_from_slice(&rec.usize_bytes.to_le_bytes());
            out[idx_cursor + 28..idx_cursor + 30].copy_from_slice(&rec.compressed_flag.to_le_bytes());
            out[idx_cursor + 30..idx_cursor + 32].copy_from_slice(&rec.flags.to_le_bytes());

            data_cursor += rec.payload.len();
            idx_cursor += DBPF_INDEX_ENTRY_SIZE;
        }

        out
    }
}

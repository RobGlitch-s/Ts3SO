#![forbid(unsafe_code)]

use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use std::time::{SystemTime, UNIX_EPOCH};

use crate::json::{JsonObj, JsonValue};

const DEFAULT_MAX_LINES: usize = 2000;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum LogStream {
    Meta,
    Stdout,
    Stderr,
}

impl LogStream {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Meta => "meta",
            Self::Stdout => "stdout",
            Self::Stderr => "stderr",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LogEntry {
    pub seq: u64,
    pub job_id: u64,
    pub stream: LogStream,
    pub timestamp_ms: u64,
    pub line: String,
}

impl LogEntry {
    pub fn to_json(&self) -> JsonValue {
        JsonObj::new()
            .insert("seq", self.seq)
            .insert("job_id", self.job_id)
            .insert("stream", self.stream.as_str())
            .insert("timestamp_ms", self.timestamp_ms)
            .insert("line", self.line.as_str())
            .build()
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum JobPhase {
    Idle,
    Running,
    Succeeded,
    Failed,
}

impl JobPhase {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Idle => "idle",
            Self::Running => "running",
            Self::Succeeded => "succeeded",
            Self::Failed => "failed",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JobStatus {
    pub job_id: u64,
    pub action: Option<String>,
    pub stage: Option<String>,
    pub dry_run: bool,
    pub phase: JobPhase,
    pub exit_code: Option<i32>,
    pub error: Option<String>,
}

impl JobStatus {
    pub fn to_json(&self) -> JsonValue {
        let mut obj = JsonObj::new()
            .insert("job_id", self.job_id)
            .insert_opt_str("action", self.action.as_deref())
            .insert_opt_str("stage", self.stage.as_deref())
            .insert("dry_run", self.dry_run)
            .insert("phase", self.phase.as_str());
        obj = match self.exit_code {
            Some(code) => obj.insert("exit_code", code),
            None => obj.insert("exit_code", JsonValue::Null),
        };
        obj.insert_opt_str("error", self.error.as_deref()).build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LogsSnapshot {
    pub requested_since: u64,
    pub next_since: u64,
    pub truncated_before: Option<u64>,
    pub job: JobStatus,
    pub lines: Vec<LogEntry>,
}

impl LogsSnapshot {
    pub fn to_json(&self) -> JsonValue {
        let lines = self.lines.iter().map(LogEntry::to_json).collect();
        let mut obj = JsonObj::new()
            .insert("requested_since", self.requested_since)
            .insert("next_since", self.next_since)
            .insert("job", self.job.to_json())
            .insert("lines", JsonValue::Array(lines));
        obj = match self.truncated_before {
            Some(seq) => obj.insert("truncated_before", seq),
            None => obj.insert("truncated_before", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug)]
struct InnerState {
    next_seq: u64,
    max_lines: usize,
    entries: VecDeque<LogEntry>,
    job: JobStatus,
}

/// Thread-safe bounded ring buffer for streaming build/session logs.
#[derive(Debug, Clone)]
pub struct LogStore {
    inner: Arc<Mutex<InnerState>>,
}

impl Default for LogStore {
    fn default() -> Self {
        Self::new(DEFAULT_MAX_LINES)
    }
}

impl LogStore {
    pub fn new(max_lines: usize) -> Self {
        Self {
            inner: Arc::new(Mutex::new(InnerState {
                next_seq: 1,
                max_lines: max_lines.max(1),
                entries: VecDeque::new(),
                job: JobStatus {
                    job_id: 0,
                    action: None,
                    stage: None,
                    dry_run: false,
                    phase: JobPhase::Idle,
                    exit_code: None,
                    error: None,
                },
            })),
        }
    }

    pub fn try_start_job(&self, action: &str, dry_run: bool) -> Result<u64, String> {
        let mut guard = self
            .inner
            .lock()
            .map_err(|_| "log lock poisoned".to_string())?;
        if guard.job.phase == JobPhase::Running {
            let active = guard.job.action.as_deref().unwrap_or("unknown");
            return Err(format!(
                "another task ('{active}', job #{}) is currently running",
                guard.job.job_id
            ));
        }
        let next_id = guard.job.job_id + 1;
        guard.job = JobStatus {
            job_id: next_id,
            action: Some(action.to_string()),
            stage: Some("Starting".to_string()),
            dry_run,
            phase: JobPhase::Running,
            exit_code: None,
            error: None,
        };
        Ok(next_id)
    }

    pub fn set_stage(&self, job_id: u64, stage: &str) {
        if let Ok(mut guard) = self.inner.lock() {
            if guard.job.job_id == job_id {
                guard.job.stage = Some(stage.to_string());
            }
        }
    }

    pub fn push(&self, job_id: u64, stream: LogStream, line: impl Into<String>) {
        let Ok(mut guard) = self.inner.lock() else {
            return;
        };
        let seq = guard.next_seq;
        guard.next_seq += 1;
        if guard.entries.len() >= guard.max_lines {
            guard.entries.pop_front();
        }
        guard.entries.push_back(LogEntry {
            seq,
            job_id,
            stream,
            timestamp_ms: now_ms(),
            line: line.into(),
        });
    }

    pub fn finish_job(&self, job_id: u64, exit_code: i32, error: Option<String>) {
        let Ok(mut guard) = self.inner.lock() else {
            return;
        };
        if guard.job.job_id != job_id {
            return;
        }
        guard.job.phase = if exit_code == 0 && error.is_none() {
            JobPhase::Succeeded
        } else {
            JobPhase::Failed
        };
        guard.job.exit_code = Some(exit_code);
        guard.job.error = error;
    }

    pub fn snapshot_since(&self, since: u64) -> LogsSnapshot {
        let Ok(guard) = self.inner.lock() else {
            return LogsSnapshot {
                requested_since: since,
                next_since: since,
                truncated_before: None,
                job: JobStatus {
                    job_id: 0,
                    action: None,
                    stage: None,
                    dry_run: false,
                    phase: JobPhase::Idle,
                    exit_code: None,
                    error: Some("log lock poisoned".to_string()),
                },
                lines: Vec::new(),
            };
        };
        let oldest_seq = guard.entries.front().map(|e| e.seq);
        let truncated_before = oldest_seq.filter(|&oldest| since > 0 && oldest > since.saturating_add(1));
        let lines: Vec<LogEntry> = guard
            .entries
            .iter()
            .filter(|e| e.seq > since)
            .cloned()
            .collect();
        let next_since = guard.next_seq.saturating_sub(1);
        LogsSnapshot {
            requested_since: since,
            next_since,
            truncated_before,
            job: guard.job.clone(),
            lines,
        }
    }
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX))
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn status_can_read_the_job_after_the_session_writes_its_first_log() {
        let store = LogStore::default();
        let id = store.try_start_job("join", false).unwrap();
        store.push(id, LogStream::Stdout, "connected");
        let status = store.snapshot_since(u64::MAX);
        assert_eq!(status.job.job_id, id);
        assert_eq!(status.truncated_before, None);
        assert!(status.lines.is_empty());
        assert_eq!(store.snapshot_since(0).lines.len(), 1);
    }

    #[test]
    fn ring_buffer_caps_capacity_and_streams_incrementally() {
        let store = LogStore::new(3);
        let job_id = store.try_start_job("host", true).expect("start job");
        assert!(store.try_start_job("join", true).is_err());

        store.push(job_id, LogStream::Meta, "line 1");
        store.push(job_id, LogStream::Stdout, "line 2");
        let snap1 = store.snapshot_since(0);
        assert_eq!(snap1.lines.len(), 2);
        assert_eq!(snap1.next_since, 2);

        store.push(job_id, LogStream::Stderr, "line 3");
        store.push(job_id, LogStream::Stdout, "line 4");
        let snap2 = store.snapshot_since(snap1.next_since);
        assert_eq!(snap2.lines.len(), 2);
        assert_eq!(snap2.lines[0].line, "line 3");
        assert_eq!(snap2.lines[1].line, "line 4");
        assert_eq!(snap2.next_since, 4);

        let full = store.snapshot_since(0);
        assert_eq!(full.lines.len(), 3);
        assert_eq!(full.lines[0].line, "line 2");

        store.finish_job(job_id, 0, None);
        assert!(store.try_start_job("stop", true).is_ok());
    }
}

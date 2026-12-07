use super::*;
use reqwest::{
    StatusCode,
    header::{ACCEPT_ENCODING, CONTENT_RANGE, ETAG, IF_RANGE, LAST_MODIFIED, RANGE},
};
use serde::{Deserialize, Serialize};
use std::sync::atomic::AtomicU64;

/// Below this size a second connection costs more than it saves.
const MIN_SIZE: u64 = 8 * 1024 * 1024;
/// Keep every part large enough that request overhead stays negligible.
const MIN_SEGMENT: u64 = 2 * 1024 * 1024;
const MAX_SEGMENTS: usize = 8;
/// Above this the size in version metadata is rarely trustworthy.
const MAX_SIZE: u64 = 2 * 1024 * 1024 * 1024;
/// One retry absorbs a dropped connection without re-reading finished parts.
const ATTEMPTS: usize = 2;

#[derive(Serialize, Deserialize, PartialEq, Eq)]
struct Record {
    url: String,
    sha1: String,
    size: u64,
    segments: usize,
    validator: Option<String>,
}

impl Record {
    /// Whether the parts on disk still describe this exact file. The segment count
    /// is deliberately excluded: changing the thread limit must not discard progress.
    fn same_file(&self, other: &Self) -> bool {
        self.url == other.url
            && self.sha1 == other.sha1
            && self.size == other.size
            && self.validator == other.validator
    }
}

/// Shared state for the workers of one segmented attempt.
#[derive(Default)]
struct Tally {
    failed: AtomicBool,
    transferred: AtomicU64,
}

fn directory(job: &Job) -> PathBuf {
    job.path.with_file_name(format!(
        ".{}.nscl-parts",
        job.path.file_name().unwrap().to_string_lossy()
    ))
}

/// Remove only files owned by this downloader; never recursively delete a cache directory.
pub(super) fn cleanup(job: &Job) {
    let root = directory(job);
    if crate::instances::reject_link(&root).is_err() {
        return;
    }
    for index in 0..MAX_SEGMENTS {
        let _ = fs::remove_file(root.join(format!("{index}.part")));
    }
    let _ = fs::remove_file(root.join("download.json"));
    let _ = fs::remove_file(root.join("download.json.part"));
    let _ = fs::remove_dir(root);
}

fn read_record(path: &Path) -> Option<Record> {
    fs::metadata(path)
        .ok()
        .filter(|meta| meta.len() < 16_384)
        .and_then(|_| fs::read(path).ok())
        .and_then(|bytes| serde_json::from_slice::<Record>(&bytes).ok())
}

fn validator(response: &reqwest::blocking::Response) -> Option<String> {
    response
        .headers()
        .get(ETAG)
        .and_then(|v| v.to_str().ok())
        .filter(|v| !v.starts_with("W/"))
        .or_else(|| {
            response
                .headers()
                .get(LAST_MODIFIED)
                .and_then(|v| v.to_str().ok())
        })
        .map(str::to_owned)
}

impl Downloader {
    /// Splits a download across up to `MAX_SEGMENTS` ranges. Returns `Ok(false)`
    /// whenever anything looks off, leaving the ordinary transfer to take over.
    pub(super) fn segmented(&self, job: &Job, url: &str, part: &Path) -> Result<bool> {
        let Some(size) = job
            .size
            .filter(|size| *size >= MIN_SIZE && *size <= MAX_SIZE)
        else {
            return Ok(false);
        };
        let wanted = self.segment_count(size);
        if wanted < 2 {
            return Ok(false);
        }
        // Probe instead of trusting Accept-Ranges; a mirror may advertise ranges and
        // still answer 200. The probe also shares the socket budget.
        let validator = match self.probe(url, size) {
            Ok(validator) => validator,
            Err(_) => {
                self.check_cancelled()?;
                return Ok(false);
            }
        };
        let root = directory(job);
        crate::instances::reject_link(&root)?;
        fs::create_dir_all(&root).map_err(|e| e.to_string())?;
        let meta = root.join("download.json");
        for path in [&meta, &meta.with_extension("json.part")] {
            crate::instances::reject_link(path)?;
        }
        let mut record = Record {
            url: url.to_owned(),
            sha1: job.sha1.to_ascii_lowercase(),
            size,
            segments: wanted,
            validator,
        };
        let previous = read_record(&meta)
            .filter(|old| old.same_file(&record) && (2..=MAX_SEGMENTS).contains(&old.segments));
        match previous {
            // Keep the layout already on disk so a changed thread count still resumes.
            Some(old) => record.segments = old.segments,
            None => {
                cleanup(job);
                fs::create_dir_all(&root).map_err(|e| e.to_string())?;
            }
        }
        if read_record(&meta).as_ref() != Some(&record) {
            super::write_json(&meta, &record)?;
        }
        let chunk = size.div_ceil(record.segments as u64);
        let mut transferred = 0;
        let mut merged = false;
        for _ in 0..ATTEMPTS {
            let tally = Tally::default();
            let results = std::thread::scope(|scope| {
                let handles: Vec<_> = (0..record.segments)
                    .map(|index| {
                        let (record, root, tally) = (&record, &root, &tally);
                        scope.spawn(move || {
                            let start = index as u64 * chunk;
                            let end = ((index as u64 + 1) * chunk).min(size) - 1;
                            let path = root.join(format!("{index}.part"));
                            self.segment(job, record, &path, start, end, tally)
                        })
                    })
                    .collect();
                handles
                    .into_iter()
                    .map(|handle| {
                        handle
                            .join()
                            .unwrap_or_else(|_| Err("分段下载线程异常。".into()))
                    })
                    .collect::<Vec<_>>()
            });
            transferred += tally.transferred.load(Ordering::Relaxed);
            self.check_cancelled()?;
            if results.iter().all(Result::is_ok) {
                merged = self.merge(job, &record, &root, part).is_ok();
                break;
            }
        }
        if merged {
            cleanup(job);
            return Ok(true);
        }
        self.check_cancelled()?;
        // Verification failed or the ranges never completed: the bytes counted so far
        // belong to an attempt that is being dropped, so take them back.
        self.rewind(transferred);
        let _ = fs::remove_file(part);
        cleanup(job);
        Ok(false)
    }

    /// Range count is capped by both the socket budget and a minimum part size, so a
    /// split download never queues more workers than it can actually run.
    fn segment_count(&self, size: u64) -> usize {
        ((size / MIN_SEGMENT) as usize)
            .min(MAX_SEGMENTS)
            .min(self.source.parallelism())
    }

    fn probe(&self, url: &str, size: u64) -> Result<Option<String>> {
        let _connection = self.connection(None)?;
        let mut response = self
            .client
            .get(url)
            .header(ACCEPT_ENCODING, "identity")
            .header(RANGE, "bytes=0-0")
            .send()
            .map_err(network_error)?;
        if response.status() != StatusCode::PARTIAL_CONTENT
            || response
                .headers()
                .get(CONTENT_RANGE)
                .and_then(|h| h.to_str().ok())
                .and_then(content_range)
                != Some((0, 0, size))
        {
            return Err("服务器不支持分段下载。".into());
        }
        let mut byte = Vec::new();
        (&mut response)
            .take(2)
            .read_to_end(&mut byte)
            .map_err(|e| e.to_string())?;
        if byte.len() != 1 {
            return Err("分段探测响应长度无效。".into());
        }
        Ok(validator(&response))
    }

    fn merge(&self, job: &Job, record: &Record, root: &Path, part: &Path) -> Result<()> {
        let mut output = File::create(part).map_err(|e| e.to_string())?;
        let mut hash = Sha1::new();
        let mut copied = 0;
        let mut buffer = [0u8; 65536];
        for index in 0..record.segments {
            let path = root.join(format!("{index}.part"));
            crate::instances::reject_link(&path)?;
            let mut input = File::open(path).map_err(|e| e.to_string())?;
            loop {
                self.check_cancelled()?;
                let read = input.read(&mut buffer).map_err(|e| e.to_string())?;
                if read == 0 {
                    break;
                }
                copied += read as u64;
                if copied > record.size {
                    return Err("分段文件长度无效。".into());
                }
                hash.update(&buffer[..read]);
                output
                    .write_all(&buffer[..read])
                    .map_err(|e| e.to_string())?;
            }
        }
        output.sync_all().map_err(|e| e.to_string())?;
        drop(output);
        self.check_cancelled()?;
        if copied != record.size || format!("{:x}", hash.finalize()) != record.sha1 {
            return Err("分段下载 SHA-1 或文件长度校验失败。".into());
        }
        replace_file(part, &job.path)
    }

    fn segment(
        &self,
        job: &Job,
        record: &Record,
        path: &Path,
        start: u64,
        end: u64,
        tally: &Tally,
    ) -> Result<()> {
        crate::instances::reject_link(path)?;
        self.check_cancelled()?;
        let expected = end - start + 1;
        let mut offset = fs::metadata(path).map(|meta| meta.len()).unwrap_or(0);
        if offset > expected {
            offset = 0;
        }
        if offset == expected {
            return Ok(());
        }
        let _connection = self.connection(Some(&tally.failed))?;
        let mut request = self
            .client
            .get(&record.url)
            .header(ACCEPT_ENCODING, "identity")
            .header(RANGE, format!("bytes={}-{}", start + offset, end));
        if let Some(validator) = &record.validator {
            request = request.header(IF_RANGE, validator);
        }
        let mut response = request.send().map_err(network_error)?;
        // Without a validator a mirror may have swapped the file behind the same URL.
        // The final SHA-1 still catches that; here only the length must line up.
        if response.status() != StatusCode::PARTIAL_CONTENT
            || response
                .headers()
                .get(CONTENT_RANGE)
                .and_then(|h| h.to_str().ok())
                .and_then(content_range)
                != Some((start + offset, end, record.size))
            || record
                .validator
                .as_ref()
                .zip(validator(&response).as_ref())
                .is_some_and(|(before, after)| before != after)
            || response
                .content_length()
                .is_some_and(|length| length != expected - offset)
        {
            return Err("分段响应与请求范围不匹配。".into());
        }
        let mut output = fs::OpenOptions::new()
            .write(true)
            .create(true)
            .append(offset > 0)
            .truncate(offset == 0)
            .open(path)
            .map_err(|e| e.to_string())?;
        let mut buffer = [0u8; 65536];
        let stage = format!(
            "下载 {}（多线程）",
            job.path.file_name().unwrap().to_string_lossy()
        );
        loop {
            self.check_cancelled()?;
            if tally.failed.load(Ordering::Relaxed) {
                return Err("分段下载已停止。".into());
            }
            let read = response.read(&mut buffer).map_err(|e| e.to_string())?;
            if read == 0 {
                break;
            }
            offset += read as u64;
            if offset > expected {
                return Err("分段响应长度超出请求范围。".into());
            }
            output
                .write_all(&buffer[..read])
                .map_err(|e| e.to_string())?;
            tally.transferred.fetch_add(read as u64, Ordering::Relaxed);
            self.update(&stage, read as u64, false);
        }
        output.sync_all().map_err(|e| e.to_string())?;
        if offset != expected {
            return Err("分段下载中断，已保留续传数据。".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests;

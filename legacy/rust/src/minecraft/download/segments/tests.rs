use super::*;
use std::{sync::atomic::AtomicU64, thread};

#[derive(Clone, Copy)]
enum Mode {
    Ranges,
    IgnoreRanges,
    InvalidRange,
    Corrupt,
    NoValidator,
    Flaky,
}

/// Every range a client asked for, in arrival order. `None` means no Range header.
type Seen = Arc<Mutex<Vec<Option<(u64, u64)>>>>;

struct Server {
    url: String,
    requests: Seen,
    bytes: Arc<AtomicU64>,
    peak: Arc<AtomicUsize>,
    stop: Arc<AtomicBool>,
    worker: Option<thread::JoinHandle<()>>,
}

impl Server {
    fn new(payload: Arc<[u8]>, mode: Mode, gate: usize) -> Self {
        let server = tiny_http::Server::http("127.0.0.1:0").unwrap();
        let url = format!("http://{}/file", server.server_addr());
        let requests = Arc::new(Mutex::new(Vec::new()));
        let bytes = Arc::new(AtomicU64::new(0));
        let peak = Arc::new(AtomicUsize::new(0));
        let stop = Arc::new(AtomicBool::new(false));
        let (seen, sent, maximum, done) =
            (requests.clone(), bytes.clone(), peak.clone(), stop.clone());
        let worker = thread::spawn(move || {
            let active = Arc::new(AtomicUsize::new(0));
            let started = Arc::new(AtomicUsize::new(0));
            let failures = Arc::new(AtomicUsize::new(0));
            thread::scope(|scope| {
                while !done.load(Ordering::Relaxed) {
                    let Some(request) = server.recv_timeout(Duration::from_millis(20)).unwrap()
                    else {
                        continue;
                    };
                    let (payload, active, started, seen, sent, maximum, failures) = (
                        payload.clone(),
                        active.clone(),
                        started.clone(),
                        seen.clone(),
                        sent.clone(),
                        maximum.clone(),
                        failures.clone(),
                    );
                    scope.spawn(move || {
                        let range = request
                            .headers()
                            .iter()
                            .find(|h| h.field.equiv("Range"))
                            .and_then(|h| h.value.as_str().strip_prefix("bytes="))
                            .and_then(|s| s.split_once('-'))
                            .and_then(|(a, b)| {
                                Some((a.parse::<u64>().ok()?, b.parse::<u64>().ok()?))
                            });
                        seen.lock().unwrap().push(range);
                        let now = active.fetch_add(1, Ordering::SeqCst) + 1;
                        maximum.fetch_max(now, Ordering::SeqCst);
                        if range.is_some_and(|range| range != (0, 0)) && gate > 0 {
                            started.fetch_add(1, Ordering::SeqCst);
                            let start = Instant::now();
                            while started.load(Ordering::SeqCst) < gate
                                && start.elapsed() < Duration::from_secs(3)
                            {
                                thread::sleep(Duration::from_millis(1));
                            }
                        }
                        let applied = if matches!(mode, Mode::IgnoreRanges) {
                            None
                        } else {
                            range
                        };
                        // Drop the first two range requests so the client has to retry.
                        if matches!(mode, Mode::Flaky)
                            && applied.is_some_and(|range| range != (0, 0))
                            && failures.fetch_add(1, Ordering::SeqCst) < 2
                        {
                            let _ = request.respond(tiny_http::Response::empty(500));
                            active.fetch_sub(1, Ordering::SeqCst);
                            return;
                        }
                        let (start, end) = applied.unwrap_or((0, payload.len() as u64 - 1));
                        let mut headers = Vec::new();
                        if !matches!(mode, Mode::NoValidator) {
                            headers.push(
                                tiny_http::Header::from_bytes("ETag", "\"stable-v1\"").unwrap(),
                            );
                        }
                        if applied.is_some() {
                            let actual_start =
                                if matches!(mode, Mode::InvalidRange) && applied != Some((0, 0)) {
                                    start + 1
                                } else {
                                    start
                                };
                            headers.push(
                                tiny_http::Header::from_bytes(
                                    "Content-Range",
                                    format!("bytes {actual_start}-{end}/{}", payload.len()),
                                )
                                .unwrap(),
                            );
                        }
                        let length = end - start + 1;
                        let body = Body {
                            payload,
                            position: start as usize,
                            end: end as usize + 1,
                            bytes: sent,
                            corrupt: matches!(mode, Mode::Corrupt),
                        };
                        let response = tiny_http::Response::new(
                            tiny_http::StatusCode(if applied.is_some() { 206 } else { 200 }),
                            headers,
                            body,
                            Some(length as usize),
                            None,
                        );
                        let _ = request.respond(response);
                        active.fetch_sub(1, Ordering::SeqCst);
                    });
                }
            });
        });
        Self {
            url,
            requests,
            bytes,
            peak,
            stop,
            worker: Some(worker),
        }
    }
}

struct Body {
    payload: Arc<[u8]>,
    position: usize,
    end: usize,
    bytes: Arc<AtomicU64>,
    corrupt: bool,
}
impl Read for Body {
    fn read(&mut self, buffer: &mut [u8]) -> std::io::Result<usize> {
        let count = buffer.len().min(16384).min(self.end - self.position);
        buffer[..count].copy_from_slice(&self.payload[self.position..self.position + count]);
        if self.corrupt && count > 0 {
            buffer[0] ^= 1;
        }
        self.position += count;
        self.bytes.fetch_add(count as u64, Ordering::Relaxed);
        if count > 1 {
            thread::sleep(Duration::from_millis(1));
        }
        Ok(count)
    }
}
impl Drop for Server {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Relaxed);
        self.worker.take().unwrap().join().unwrap();
    }
}

fn payload() -> Arc<[u8]> {
    (0..MIN_SIZE + 123)
        .map(|i| (i % 251) as u8)
        .collect::<Vec<_>>()
        .into()
}
fn temporary() -> tempfile::TempDir {
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("target/test-work");
    fs::create_dir_all(&root).unwrap();
    tempfile::tempdir_in(root).unwrap()
}
fn job(root: &Path, server: &Server, payload: &[u8]) -> Job {
    Job {
        url: server.url.clone(),
        path: root.join("payload.bin"),
        sha1: format!("{:x}", Sha1::digest(payload)),
        size: Some(payload.len() as u64),
    }
}
fn downloader(threads: u8, cancel: Arc<AtomicBool>, reporter: Reporter) -> Downloader {
    Downloader::new(
        Source {
            parallel_downloads: threads,
            proxy_mode: ProxyMode::Direct,
            ..Default::default()
        },
        cancel,
        reporter,
    )
    .unwrap()
}
fn record(job: &Job) -> Record {
    serde_json::from_slice(&fs::read(directory(job).join("download.json")).unwrap()).unwrap()
}

#[test]
fn cloned_downloaders_share_one_connection_budget() {
    let d = downloader(2, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}));
    let active = AtomicUsize::new(0);
    let peak = AtomicUsize::new(0);
    thread::scope(|scope| {
        for _ in 0..8 {
            let (d, active, peak) = (d.clone(), &active, &peak);
            scope.spawn(move || {
                let _connection = d.connection(None).unwrap();
                let now = active.fetch_add(1, Ordering::SeqCst) + 1;
                peak.fetch_max(now, Ordering::SeqCst);
                thread::sleep(Duration::from_millis(10));
                active.fetch_sub(1, Ordering::SeqCst);
            });
        }
    });
    assert!(peak.load(Ordering::SeqCst) <= 2);
    assert_eq!(d.active_connections(), 0);
    let single = downloader(1, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}));
    let _held = single.connection(None).unwrap();
    let (tx, rx) = std::sync::mpsc::channel();
    let other = single.clone();
    let worker = thread::spawn(move || {
        tx.send(other.connection(None).is_err()).unwrap();
    });
    single.cancel.store(true, Ordering::SeqCst);
    assert!(rx.recv_timeout(Duration::from_secs(2)).unwrap());
    worker.join().unwrap();
}

#[test]
fn ranges_run_concurrently_and_merge_uneven_segments_with_a_complete_hash_check() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::Ranges, 4);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    let d = downloader(8, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}));
    d.download(&job).unwrap();
    assert_eq!(fs::read(&job.path).unwrap().as_slice(), bytes.as_ref());
    assert!(server.peak.load(Ordering::SeqCst) >= 4);
    assert_eq!(server.requests.lock().unwrap().len(), 5);
    assert!(!directory(&job).exists());
    assert_eq!(d.active_connections(), 0);
}

#[test]
fn ignored_or_invalid_ranges_fall_back_to_a_verified_ordinary_download() {
    let bytes = payload();
    for mode in [Mode::IgnoreRanges, Mode::InvalidRange] {
        let server = Server::new(bytes.clone(), mode, 0);
        let root = temporary();
        let job = job(root.path(), &server, &bytes);
        fs::write(&job.path, b"previous destination").unwrap();
        downloader(8, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}))
            .download(&job)
            .unwrap();
        assert_eq!(fs::read(&job.path).unwrap().as_slice(), bytes.as_ref());
        assert!(server.requests.lock().unwrap().iter().any(Option::is_none));
        assert!(!directory(&job).exists());
    }
}

#[test]
fn cancellation_keeps_partial_segments_and_the_next_downloader_resumes_them() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::Ranges, 0);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    fs::write(&job.path, b"previous destination").unwrap();
    let cancel = Arc::new(AtomicBool::new(false));
    let trigger = cancel.clone();
    let d = downloader(
        4,
        cancel,
        Arc::new(move |p| {
            if p.bytes_downloaded >= MIN_SIZE / 3 {
                trigger.store(true, Ordering::Relaxed);
            }
        }),
    );
    assert!(d.download(&job).is_err());
    assert_eq!(fs::read(&job.path).unwrap(), b"previous destination");
    assert!(directory(&job).join("download.json").is_file());
    let index = server.requests.lock().unwrap().len();
    downloader(4, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}))
        .download(&job)
        .unwrap();
    assert_eq!(fs::read(&job.path).unwrap().as_slice(), bytes.as_ref());
    let chunk = (bytes.len() as u64).div_ceil(4);
    assert!(
        server.requests.lock().unwrap()[index..]
            .iter()
            .flatten()
            .any(|(start, _)| *start > 0 && start % chunk != 0)
    );
}

#[test]
fn a_mirror_without_a_validator_still_resumes_the_parts_it_already_sent() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::NoValidator, 0);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    let cancel = Arc::new(AtomicBool::new(false));
    let trigger = cancel.clone();
    let d = downloader(
        4,
        cancel,
        Arc::new(move |p| {
            if p.bytes_downloaded >= MIN_SIZE / 3 {
                trigger.store(true, Ordering::Relaxed);
            }
        }),
    );
    assert!(d.download(&job).is_err());
    assert!(!job.path.exists());
    let index = server.requests.lock().unwrap().len();
    downloader(4, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}))
        .download(&job)
        .unwrap();
    assert_eq!(fs::read(&job.path).unwrap().as_slice(), bytes.as_ref());
    let chunk = (bytes.len() as u64).div_ceil(4);
    assert!(
        server.requests.lock().unwrap()[index..]
            .iter()
            .flatten()
            .any(|(start, _)| *start > 0 && start % chunk != 0)
    );
}

#[test]
fn a_changed_thread_limit_reuses_the_parts_already_on_disk() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::Ranges, 0);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    let cancel = Arc::new(AtomicBool::new(false));
    let trigger = cancel.clone();
    let d = downloader(
        4,
        cancel,
        Arc::new(move |p| {
            if p.bytes_downloaded >= MIN_SIZE / 4 {
                trigger.store(true, Ordering::Relaxed);
            }
        }),
    );
    assert!(d.download(&job).is_err());
    assert_eq!(record(&job).segments, 4);

    let cancel = Arc::new(AtomicBool::new(false));
    let trigger = cancel.clone();
    let d = downloader(
        8,
        cancel,
        Arc::new(move |p| {
            if p.bytes_downloaded >= MIN_SIZE / 4 {
                trigger.store(true, Ordering::Relaxed);
            }
        }),
    );
    assert!(d.download(&job).is_err());
    let meta = record(&job);
    assert_eq!(meta.segments, 4, "a new limit must not re-split the file");
    assert!(!directory(&job).join("4.part").exists());
    assert!((0..4).any(|index| {
        fs::metadata(directory(&job).join(format!("{index}.part"))).is_ok_and(|meta| meta.len() > 0)
    }));
}

#[test]
fn a_dropped_range_is_retried_instead_of_falling_back_to_one_stream() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::Flaky, 0);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    downloader(8, Arc::new(AtomicBool::new(false)), Arc::new(|_| {}))
        .download(&job)
        .unwrap();
    assert_eq!(fs::read(&job.path).unwrap().as_slice(), bytes.as_ref());
    assert!(
        server.requests.lock().unwrap().iter().all(Option::is_some),
        "a retried range must not turn into a plain transfer"
    );
    assert!(!directory(&job).exists());
}

#[test]
fn corrupt_segments_and_failed_fallback_never_replace_an_existing_destination() {
    let bytes = payload();
    let server = Server::new(bytes.clone(), Mode::Corrupt, 0);
    let root = temporary();
    let job = job(root.path(), &server, &bytes);
    fs::write(&job.path, b"previous destination").unwrap();
    let observed = Arc::new(Mutex::new(Vec::new()));
    let capture = observed.clone();
    assert!(
        downloader(
            8,
            Arc::new(AtomicBool::new(false)),
            Arc::new(move |p| capture.lock().unwrap().push(p)),
        )
        .download(&job)
        .is_err()
    );
    assert_eq!(fs::read(&job.path).unwrap(), b"previous destination");
    assert!(!directory(&job).exists());
    // The discarded segmented attempt must give its bytes back, otherwise the UI
    // shows more transferred than the file actually contains.
    let events = observed.lock().unwrap();
    assert!(events.iter().all(|p| {
        p.total_bytes
            .is_none_or(|total| p.bytes_downloaded <= total)
    }));
}

#[test]
fn local_throttled_transfer_compares_one_connection_with_parallel_ranges() {
    let bytes = payload();
    let root = temporary();
    let mut timings = Vec::new();
    for connections in [1, 8] {
        let server = Server::new(bytes.clone(), Mode::Ranges, 0);
        let destination = root.path().join(format!("{connections}"));
        let job = job(&destination, &server, &bytes);
        let start = Instant::now();
        downloader(
            connections,
            Arc::new(AtomicBool::new(false)),
            Arc::new(|_| {}),
        )
        .download(&job)
        .unwrap();
        timings.push(start.elapsed().as_secs_f64());
        assert!(verified(&job.path, &job.sha1, job.size).unwrap());
        assert!(server.bytes.load(Ordering::Relaxed) >= bytes.len() as u64);
    }
    println!(
        "Local per-connection throttling: single={:.3}s, parallel={:.3}s, speedup={:.2}x",
        timings[0],
        timings[1],
        timings[0] / timings[1]
    );
}

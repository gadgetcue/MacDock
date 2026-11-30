//! Serialized Explorer calls. Queue locks are never held while calling the shell.
use std::collections::{HashMap, VecDeque};
use std::sync::{Condvar, Mutex, OnceLock};
type Job = Box<dyn FnOnce() + Send>;
#[derive(Default)]
struct Pending { order: VecDeque<String>, jobs: HashMap<String, Job> }
impl Pending {
    fn push(&mut self, key: String, job: Job) {
        self.order.retain(|old| old != &key);
        self.order.push_back(key.clone());
        self.jobs.insert(key, job);
    }
}
static QUEUE: OnceLock<(Mutex<Pending>, Condvar)> = OnceLock::new();
thread_local! { static WORKER: std::cell::Cell<bool> = const { std::cell::Cell::new(false) }; }
pub fn is_worker() -> bool { WORKER.with(|v| v.get()) }
pub fn post(key: String, job: impl FnOnce() + Send + 'static) {
    let (queue, wake) = QUEUE.get_or_init(|| {
        std::thread::Builder::new().name("ExplorerWorker".into()).spawn(run).expect("Explorer worker");
        (Mutex::new(Pending::default()), Condvar::new())
    });
    let mut q = queue.lock().unwrap_or_else(|p| p.into_inner());
    q.push(key, Box::new(job));
    wake.notify_one();
}
fn run() {
    WORKER.with(|v| v.set(true));
    // get_or_init finishes before the first job can be observed.
    let (queue, wake) = QUEUE.get_or_init(|| unreachable!());
    loop {
        let (key, job) = {
            let mut q = queue.lock().unwrap_or_else(|p| p.into_inner());
            while q.order.is_empty() { q = wake.wait(q).unwrap_or_else(|p| p.into_inner()); }
            let key = q.order.pop_front().unwrap();
            let job = q.jobs.remove(&key).unwrap();
            (key, job)
        };
        let t = std::time::Instant::now();
        crate::util::log(&format!("SHELL begin {}", key));
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(job));
        crate::util::log(&format!("SHELL end {} {}ms", key, t.elapsed().as_millis()));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn latest_state_runs_after_prior_cleanup_and_before_barrier() {
        let mut q = Pending::default();
        q.push("taskbar".into(), Box::new(|| panic!("obsolete hide")));
        q.push("appbar".into(), Box::new(|| {}));
        for _ in 0..1000 { q.push("taskbar".into(), Box::new(|| {})); }
        q.push("shutdown-complete".into(), Box::new(|| {}));
        assert_eq!(q.jobs.len(), 3);
        assert_eq!(q.order.iter().map(String::as_str).collect::<Vec<_>>(),
                   vec!["appbar", "taskbar", "shutdown-complete"]);
        while let Some(key) = q.order.pop_front() { q.jobs.remove(&key).unwrap()(); }
    }
}

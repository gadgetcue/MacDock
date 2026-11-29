//! Bounded STA shell lookup pool. Window procedures only read snapshots and try_send.
use std::collections::{HashMap, HashSet};
use std::sync::{Arc, Mutex, OnceLock, mpsc::{sync_channel, SyncSender}};
use std::time::{Duration, Instant};
use windows::Win32::System::Com::*;

#[derive(Clone)]
pub struct Value { pub directory: bool, pub exists: bool, pub link: Option<String>, at: Instant }
#[derive(Default)]
struct State { values: HashMap<String, Value>, pending: HashSet<String> }
struct Pool { tx: SyncSender<String>, state: Arc<Mutex<State>> }
static POOL: OnceLock<Pool> = OnceLock::new();

fn pool() -> &'static Pool {
    POOL.get_or_init(|| {
        let (tx, rx) = sync_channel::<String>(128);
        let rx = Arc::new(Mutex::new(rx));
        let state = Arc::new(Mutex::new(State::default()));
        for _ in 0..2 {
            let rx = rx.clone(); let state = state.clone();
            std::thread::spawn(move || unsafe {
                let _ = CoInitializeEx(None, COINIT_APARTMENTTHREADED);
                loop {
                    let path = match rx.lock().unwrap_or_else(|p| p.into_inner()).recv() { Ok(p) => p, Err(_) => break };
                    let result = std::panic::catch_unwind(|| {
                        let file = std::fs::metadata(&path).ok();
                        Value { directory: file.as_ref().is_some_and(|m| m.is_dir()), exists: file.is_some(),
                            link: if path.to_lowercase().ends_with(".lnk") { crate::dock::resolve_lnk_target(&path) } else { None }, at: Instant::now() }
                    });
                    {
                        let mut s = state.lock().unwrap_or_else(|p| p.into_inner());
                        s.pending.remove(&path);
                        if let Ok(value) = result {
                            if s.values.len() >= 4096 { s.values.clear(); }
                            s.values.insert(path, value);
                        }
                    }
                    let hwnd = crate::MSG_HWND.load(std::sync::atomic::Ordering::Relaxed);
                    if hwnd != 0 {
                        let _ = windows::Win32::UI::WindowsAndMessaging::PostMessageW(Some(crate::sys::hw(hwnd)), crate::WM_WINS_CHANGED, windows::Win32::Foundation::WPARAM(0), windows::Win32::Foundation::LPARAM(0));
                    }
                }
                CoUninitialize();
            });
        }
        Pool { tx, state }
    })
}

pub fn get(path: &str) -> Option<Value> {
    let p = pool();
    // A busy worker can delay metadata, never a window message.
    let Ok(mut s) = p.state.try_lock() else { return None };
    let value = s.values.get(path).cloned();
    if value.as_ref().is_none_or(|v| v.at.elapsed() > Duration::from_secs(30)) && s.pending.len() < 128 && s.pending.insert(path.to_string()) {
        if p.tx.try_send(path.to_string()).is_err() { s.pending.remove(path); }
    }
    value
}

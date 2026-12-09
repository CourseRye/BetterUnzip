//! 停止时当前这一步卡住（例如系统调用不返回）的情况，不依赖 7-Zip，任何系统都能跑。

use std::path::PathBuf;
use std::sync::mpsc;
use std::sync::{Arc, Mutex};
use std::time::Duration;

use bu_core::engine::{Engine, Event, TaskSource};
use bu_core::history::HistoryStore;
use bu_core::models::ArchiveMode;
use bu_core::passwords::PasswordStore;
use bu_core::settings::SettingsStore;

fn work(name: &str) -> PathBuf {
    let d = std::env::temp_dir().join(format!("bu-engine-{name}-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&d);
    std::fs::create_dir_all(&d).unwrap();
    d
}

#[test]
fn abandon_stuck_run_frees_engine() {
    let w = work("abandon");
    let settings = Arc::new(SettingsStore::new(&w.join("s.json")));
    let passwords = Arc::new(PasswordStore::new(&w.join("p.json"), &w.join("bk")));
    let history = Arc::new(HistoryStore::new(&w.join("h.jsonl")));

    // 第一轮的后台线程在第一个事件里卡住，模拟卡在系统调用里
    let (blocked_tx, blocked_rx) = mpsc::channel::<()>();
    let (release_tx, release_rx) = mpsc::channel::<()>();
    let gate = Mutex::new(Some((blocked_tx, release_rx)));
    let (ev_tx, ev_rx) = mpsc::channel::<Event>();
    let ev_tx = Mutex::new(ev_tx);
    let engine = Engine::new(settings, passwords, history, &w.join("没有这个.dll"), move |e| {
        if matches!(e, Event::RunStarted) {
            if let Some((blocked, release)) = gate.lock().unwrap().take() {
                blocked.send(()).unwrap();
                release.recv().unwrap();
            }
        }
        let _ = ev_tx.lock().unwrap().send(e);
    });

    let file = w.join("a.7z");
    std::fs::write(&file, b"x").unwrap();
    engine.enqueue(vec![file.clone()], TaskSource::User, ArchiveMode::Extract);
    blocked_rx.recv_timeout(Duration::from_secs(5)).expect("后台线程应开始");
    let run = engine.current_run();

    // 没点停止时不会强制结束
    assert!(!engine.abandon_stuck_run(run));
    engine.stop_now();
    assert!(engine.is_busy(), "卡住时停不下来");
    // 旧的编号不会结束别的轮次
    assert!(!engine.abandon_stuck_run(run + 1));
    assert!(engine.abandon_stuck_run(run));
    assert!(!engine.is_busy());
    let finished = loop {
        match ev_rx.recv_timeout(Duration::from_secs(5)).expect("应收到结束事件") {
            Event::RunFinished(s) => break s,
            _ => continue,
        }
    };
    assert!(finished.stopped);

    // 强制结束后可以马上开始新的一轮
    engine.enqueue(vec![file], TaskSource::User, ArchiveMode::Extract);
    assert!(engine.current_run() > run);

    // 放开卡住的旧线程：它退出时不能再发出第二个结束事件
    release_tx.send(()).unwrap();
    let mut new_run_finished = 0;
    while let Ok(e) = ev_rx.recv_timeout(Duration::from_millis(500)) {
        if let Event::RunFinished(s) = e {
            assert!(!s.stopped, "只应有新一轮正常结束");
            new_run_finished += 1;
        }
    }
    assert_eq!(new_run_finished, 1);
    assert!(!engine.is_busy());
    let _ = std::fs::remove_dir_all(w);
}

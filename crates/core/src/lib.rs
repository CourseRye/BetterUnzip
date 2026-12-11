//! BetterUnzip 的核心：找密码、解压、整理、任务队列。界面无关，可以单独测试。

pub mod collector;
pub mod engine;
pub mod fileops;
pub mod history;
pub mod keys;
pub mod layout;
pub mod models;
pub mod naming;
pub mod passwords;
pub mod processor;
pub mod settings;
pub mod sevenzip;
pub mod single_instance;
pub mod watcher;
pub mod zipcheck;
pub mod zipenc;

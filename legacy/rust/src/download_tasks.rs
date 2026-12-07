use crate::minecraft::{LoaderVersion, VersionEntry};
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    time::Instant,
};

#[derive(Clone, Serialize, Deserialize)]
pub enum Operation {
    Repair {
        plan: Box<crate::minecraft::health::RepairPlan>,
    },
    Game {
        entry: VersionEntry,
        loader: Option<LoaderVersion>,
    },
    Java {
        major: u32,
    },
    DownloadMod {
        version: Box<crate::content::ContentVersion>,
        directory: PathBuf,
    },
    Content {
        plan: Box<crate::content::InstallPlan>,
        backup: bool,
        pack_instance: String,
    },
    UpdatePack {
        plan: Box<crate::content::PackUpdatePlan>,
    },
}

impl Operation {
    pub fn label(&self) -> String {
        match self {
            Self::Repair { plan } => format!("修复实例 {}", plan.instance.name),
            Self::Game { entry, loader } => loader
                .as_ref()
                .map(LoaderVersion::label)
                .unwrap_or_else(|| format!("Minecraft {}", entry.id)),
            Self::Java { major } => format!("Java {major}"),
            Self::DownloadMod { version, .. } => {
                format!("下载模组 {} {}", version.name, version.version_number)
            }
            Self::Content { plan, .. } => match plan.as_ref() {
                crate::content::InstallPlan::Pack(p) => {
                    format!("安装整合包 {} {}", p.name, p.version)
                }
                crate::content::InstallPlan::Mod(p) => format!(
                    "{} · 安装 {} 个模组及依赖",
                    p.target.instance.name,
                    p.versions.len()
                ),
                crate::content::InstallPlan::Resource(p) => format!(
                    "{} · 安装{} {}",
                    p.target.instance.name,
                    p.kind.label(),
                    p.version.name
                ),
                crate::content::InstallPlan::Remove(p) => format!(
                    "{} · 卸载 {} 个模组",
                    p.target.instance.name,
                    p.entries.len()
                ),
            },
            Self::UpdatePack { plan } => {
                format!("{} · 升级至 {}", plan.instance.name, plan.next.version)
            }
        }
    }
}

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
pub enum State {
    Queued,
    Running,
    Complete,
    Failed,
    Cancelled,
}
impl State {
    pub fn label(&self) -> &'static str {
        match self {
            Self::Queued => "等待中",
            Self::Running => "进行中",
            Self::Complete => "已完成",
            Self::Failed => "失败",
            Self::Cancelled => "已取消",
        }
    }
}
#[derive(Clone, Serialize, Deserialize)]
#[serde(try_from = "StoredItem")]
pub struct Item {
    pub id: String,
    pub operation: Operation,
    pub state: State,
    pub created: u64,
    pub message: String,
}

#[derive(Deserialize)]
struct StoredItem {
    id: String,
    operation: Option<Operation>,
    entry: Option<VersionEntry>,
    loader: Option<LoaderVersion>,
    state: State,
    created: u64,
    message: String,
}
impl TryFrom<StoredItem> for Item {
    type Error = String;
    fn try_from(value: StoredItem) -> Result<Self, String> {
        let operation = match (value.operation, value.entry, value.loader) {
            (Some(operation), None, None) => operation,
            (None, Some(entry), loader) => Operation::Game { entry, loader },
            _ => return Err("下载任务类型无效。".into()),
        };
        Ok(Self {
            id: value.id,
            operation,
            state: value.state,
            created: value.created,
            message: value.message,
        })
    }
}
pub struct Queue {
    pub items: Vec<Item>,
    pub active: Option<String>,
    pub enabled: bool,
    pub error: Option<String>,
    path: PathBuf,
}
impl Queue {
    pub fn load(root: &Path) -> Self {
        let path = root.join(".nscl/download-tasks.json");
        let result = (|| -> Result<Vec<Item>, String> {
            for p in path.ancestors() {
                crate::instances::reject_link(p)?;
            }
            if !path.exists() {
                return Ok(Vec::new());
            }
            let file = std::fs::File::open(&path).map_err(|e| e.to_string())?;
            if file.metadata().map_err(|e| e.to_string())?.len() > 64 * 1024 * 1024 {
                return Err("下载任务记录过大。".into());
            }
            let mut items: Vec<Item> =
                serde_json::from_reader(file).map_err(|_| "下载任务记录损坏，原文件已保留。")?;
            if items.len() > 2000 {
                return Err("下载任务记录过多。".into());
            }
            for item in &mut items {
                if item.state == State::Running {
                    item.state = State::Queued;
                    item.message = "上次退出前未完成，请继续队列。".into();
                }
            }
            Ok(items)
        })();
        let (items, error) = match result {
            Ok(items) => (items, None),
            Err(e) => (Vec::new(), Some(e)),
        };
        Self {
            items,
            active: None,
            enabled: false,
            error,
            path,
        }
    }
    pub fn root_matches(&self, root: &Path) -> bool {
        self.path == root.join(".nscl/download-tasks.json")
    }
    pub fn save(&mut self) {
        let result = (|| {
            for p in self.path.ancestors() {
                crate::instances::reject_link(p)?;
            }
            if serde_json::to_vec(&self.items)
                .map_err(|e| e.to_string())?
                .len()
                > 64 * 1024 * 1024
            {
                return Err("任务记录超过 64 MiB，请清理已完成历史后重试。".into());
            }
            crate::store::write_json(&self.path, &self.items)
        })();
        if let Err(e) = result {
            self.error = Some(e);
            self.enabled = false;
        }
    }
    pub fn enqueue(
        &mut self,
        entry: VersionEntry,
        loader: Option<LoaderVersion>,
        running: bool,
    ) -> Option<String> {
        self.enqueue_operation(Operation::Game { entry, loader }, running)
    }
    pub fn enqueue_operation(&mut self, operation: Operation, running: bool) -> Option<String> {
        if self.error.is_some() {
            return None;
        }
        let id = format!("task-{}", uuid::Uuid::new_v4().simple());
        self.items.push(Item {
            id: id.clone(),
            operation,
            state: if running {
                State::Running
            } else {
                State::Queued
            },
            created: crate::accounts::now(),
            message: String::new(),
        });
        if running {
            self.active = Some(id.clone());
        }
        // Keep pending work; trim only completed history.
        while self.items.len() > 500 {
            if let Some(i) = self
                .items
                .iter()
                .position(|i| matches!(i.state, State::Complete | State::Failed | State::Cancelled))
            {
                self.items.remove(i);
            } else {
                break;
            }
        }
        self.save();
        if self.error.is_some() {
            self.items.retain(|item| item.id != id);
            if self.active.as_ref() == Some(&id) {
                self.active = None;
            }
            None
        } else {
            Some(id)
        }
    }
    pub fn finish(&mut self, state: State, message: String) {
        if let Some(id) = self.active.take() {
            if let Some(item) = self.items.iter_mut().find(|i| i.id == id) {
                item.state = state;
                item.message = message;
            }
            self.save();
        }
    }
}
pub struct Rate {
    start: Instant,
    last: Instant,
    bytes: u64,
    pub speed: f64,
}
impl Default for Rate {
    fn default() -> Self {
        Self {
            start: Instant::now(),
            last: Instant::now(),
            bytes: 0,
            speed: 0.0,
        }
    }
}
impl Rate {
    pub fn update(&mut self, bytes: u64) {
        let dt = self.last.elapsed().as_secs_f64();
        if bytes >= self.bytes && dt > 0.1 {
            let sample = (bytes - self.bytes) as f64 / dt;
            self.speed = if self.speed == 0.0 {
                sample
            } else {
                self.speed * 0.7 + sample * 0.3
            };
            self.last = Instant::now();
            self.bytes = bytes;
        } else if bytes < self.bytes {
            self.bytes = bytes;
            self.last = Instant::now();
        }
    }
    pub fn label(&self, p: &crate::minecraft::Progress) -> String {
        let eta = p
            .total_bytes
            .filter(|_| self.speed > 1.0)
            .map(|n| {
                format!(
                    " · 预计剩余 {:.0} 秒",
                    n.saturating_sub(p.bytes_downloaded) as f64 / self.speed
                )
            })
            .unwrap_or_default();
        format!(
            "{:.1} MiB/s · 已用 {} 秒{eta}",
            self.speed / 1048576.0,
            self.start.elapsed().as_secs()
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn legacy_and_mixed_tasks_keep_status_and_recover_running_work() {
        let root = tempfile::tempdir().unwrap();
        let path = root.path().join(".nscl/download-tasks.json");
        crate::store::write_json(&path, &serde_json::json!([{
            "id":"old-task", "entry":{"id":"1.20.1","type":"release","url":"https://example.com/version.json","sha1":"0".repeat(40)},
            "loader":null,"state":"Complete","created":1,"message":"previous install"
        }])).unwrap();
        let mut queue = Queue::load(root.path());
        assert!(queue.error.is_none());
        assert!(matches!(queue.items[0].operation, Operation::Game { .. }));
        queue
            .enqueue_operation(Operation::Java { major: 21 }, true)
            .unwrap();
        queue.finish(State::Cancelled, "cancelled".into());
        queue
            .enqueue_operation(Operation::Java { major: 17 }, true)
            .unwrap();
        let restored = Queue::load(root.path());
        assert!(restored.items[0].state == State::Complete);
        assert!(restored.items[1].state == State::Cancelled);
        assert!(restored.items[2].state == State::Queued);
        assert!(!restored.enabled);
        assert!(restored.active.is_none());
    }
    #[test]
    fn queue_survives_restart_without_automatically_executing() {
        let parent = Path::new(env!("CARGO_MANIFEST_DIR")).join("target/test-work");
        std::fs::create_dir_all(&parent).unwrap();
        let root = tempfile::tempdir_in(parent).unwrap();
        let mut q = Queue::load(root.path());
        q.enqueue(
            VersionEntry {
                id: "test".into(),
                kind: "release".into(),
                url: "https://example.com".into(),
                sha1: "0".repeat(40),
                release_time: String::new(),
            },
            None,
            true,
        );
        let q = Queue::load(root.path());
        assert_eq!(q.items.len(), 1);
        assert!(q.items[0].state == State::Queued);
        assert!(!q.enabled);
    }
}

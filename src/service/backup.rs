use super::{Event, GameService, Settings, Task, reporter, send};
use crate::{
    instances::{
        Instance,
        backup::{self, CloneOptions, Scope, Snapshot},
    },
    minecraft::Downloader,
    store,
};

#[derive(Clone)]
pub enum Action {
    List,
    Create(Scope),
    World(String),
    Pin(String, bool),
    Prune,
    Restore(String),
    Clone(CloneOptions),
}
pub(super) enum BackupEvent {
    Listed(String, Vec<Snapshot>),
    Done(String),
    Cloned(Instance),
}

#[derive(Clone)]
pub(super) struct Automatic {
    pub root: std::path::PathBuf,
    pub instance: Instance,
    pub destination: std::path::PathBuf,
    pub policy: backup::Policy,
}

impl GameService {
    pub(crate) fn run_automatic_backup(&mut self, ctx: &egui::Context) -> bool {
        if self.busy() || self.game.is_some() {
            return false;
        }
        let Some(request) = self.pending_backup.take() else {
            return false;
        };
        let previous_error = self.error.take();
        self.begin(Task::Content);
        self.error = previous_error;
        self.progress.stage = format!("自动备份 {} 的存档", request.instance.name);
        let (sender, context, cancel) = (self.sender.clone(), ctx.clone(), self.cancel.clone());
        let source = crate::minecraft::Source {
            paused: self.paused.clone(),
            ..Default::default()
        };
        std::thread::spawn(move || {
            let result =
                Downloader::new(source, cancel, reporter(&sender, &context)).and_then(|d| {
                    backup::create_automatic(
                        &request.root,
                        &request.instance,
                        &request.destination,
                        &request.policy,
                        &d,
                    )
                });
            let event = match result {
                Ok(Some(_)) => {
                    Event::Backup(BackupEvent::Done("游戏退出后的存档自动备份已完成。".into()))
                }
                Ok(None) => {
                    Event::Backup(BackupEvent::Done("此实例没有存档，无需自动备份。".into()))
                }
                Err(e) => Event::Failed(format!("自动备份未完成：{e}")),
            };
            send(&sender, &context, event);
        });
        true
    }
    pub fn backup_action(
        &mut self,
        instance: &Instance,
        action: Action,
        settings: &Settings,
        ctx: &egui::Context,
    ) {
        if self.busy() || (self.game.is_some() && !matches!(action, Action::List)) {
            return;
        }
        if !self.instances.iter().any(|i| i == instance) {
            self.error = Some("实例已变更，请重新打开备份窗口。".into());
            return;
        }
        self.begin(Task::Content);
        self.progress.stage = "处理实例备份与克隆".into();
        let (root, destination, instance, sender, ctx, cancel) = (
            store::game_directory(settings),
            backup::directory(settings),
            instance.clone(),
            self.sender.clone(),
            ctx.clone(),
            self.cancel.clone(),
        );
        let source = crate::minecraft::Source {
            paused: self.paused.clone(),
            ..Default::default()
        };
        let policy = settings.backup_policy.clone();
        std::thread::spawn(move || {
            let result =
                Downloader::new(source, cancel, reporter(&sender, &ctx)).and_then(
                    |d| match action {
                        Action::List => backup::list(&destination, &instance)
                            .map(|s| BackupEvent::Listed(instance.id.clone(), s)),
                        Action::World(world) => {
                            backup::create_world(&root, &instance, &destination, &world, &d)
                                .map(|_| BackupEvent::Done(format!("存档 {world} 备份完成。")))
                        }
                        Action::Pin(id, pinned) => {
                            backup::set_pinned(&root, &instance, &destination, &id, pinned).map(
                                |_| {
                                    BackupEvent::Done(
                                        if pinned {
                                            "备份已固定。"
                                        } else {
                                            "已取消固定。"
                                        }
                                        .into(),
                                    )
                                },
                            )
                        }
                        Action::Prune => {
                            backup::prune_automatic(&root, &instance, &destination, &policy, &d)
                                .map(|n| BackupEvent::Done(format!("已清理 {n} 份自动备份。")))
                        }
                        Action::Create(scope) => {
                            backup::create(&root, &instance, &destination, scope, false, &d).map(
                                |s| {
                                    BackupEvent::Done(format!(
                                        "{}备份完成（{:.1} MiB）。",
                                        scope.label(),
                                        s.bytes as f64 / 1048576.0
                                    ))
                                },
                            )
                        }
                        Action::Restore(id) => {
                            backup::restore(&root, &instance, &destination, &id, &d).map(|()| {
                                BackupEvent::Done("恢复完成；恢复前的数据已另存为恢复点。".into())
                            })
                        }
                        Action::Clone(options) => {
                            backup::clone_instance(&root, &instance, &options, &d)
                                .map(BackupEvent::Cloned)
                        }
                    },
                );
            send(
                &sender,
                &ctx,
                match result {
                    Ok(event) => Event::Backup(event),
                    Err(e) => Event::Failed(e),
                },
            );
        });
    }
    pub(super) fn apply_backup(&mut self, event: BackupEvent, settings: &Settings) {
        self.task = Task::Idle;
        match event {
            BackupEvent::Listed(id, snapshots) => {
                self.backup_instance = id;
                self.backup_snapshots = snapshots;
            }
            BackupEvent::Done(message) => {
                self.notice = message;
                self.backup_instance.clear();
                self.refresh(settings);
                self.local = Default::default();
                self.content = Default::default();
            }
            BackupEvent::Cloned(instance) => {
                self.selected = instance.id;
                self.refresh(settings);
                self.notice = "实例已复制为新的独立实例。".into();
                self.backup_instance.clear();
            }
        }
    }
}

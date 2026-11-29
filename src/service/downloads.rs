use super::*;
use crate::content::{self, InstallPlan, Modrinth};
use crate::download_tasks::Operation;

impl GameService {
    pub fn enqueue_operation(&mut self, operation: Operation, settings: &Settings) -> bool {
        let root = store::game_directory(settings);
        if !self.queue.root_matches(&root) {
            if self.queue.active.is_some() {
                return false;
            }
            self.queue = crate::download_tasks::Queue::load(&root);
        }
        if self.queue.enqueue_operation(operation, false).is_none() {
            self.error = self.queue.error.clone();
            return false;
        }
        self.notice = "任务已加入队列，可在下载任务中心继续。".into();
        true
    }

    pub(super) fn start_operation(
        &mut self,
        operation: Operation,
        settings: &Settings,
        ctx: &egui::Context,
    ) {
        if self.busy() || self.game.is_some() {
            return;
        }
        let root = store::game_directory(settings);
        if !self.queue.root_matches(&root) {
            self.queue = crate::download_tasks::Queue::load(&root);
        }
        if self.queue.active.is_none()
            && self
                .queue
                .enqueue_operation(operation.clone(), true)
                .is_none()
        {
            self.error = self.queue.error.clone();
            return;
        }
        match &operation {
            Operation::Content { plan, .. } if matches!(plan.as_ref(), InstallPlan::Pack(_)) => {
                if let InstallPlan::Pack(pack) = plan.as_ref() {
                    self.begin_pack_import(pack.name.clone());
                }
            }
            Operation::Game { .. } | Operation::Java { .. } => self.begin(Task::Install),
            _ => self.begin(Task::Content),
        }
        self.progress.stage = operation.label();
        let (settings, sender, context, cancel) = (
            settings.clone(),
            self.sender.clone(),
            ctx.clone(),
            self.cancel.clone(),
        );
        std::thread::spawn(move || {
            let result =
                Downloader::new(settings.source.clone(), cancel, reporter(&sender, &context))
                    .and_then(|d| execute(operation, &root, &settings, &d));
            send(&sender, &context, result.unwrap_or_else(Event::Failed));
        });
    }

    pub fn run_queue(&mut self, settings: &Settings, ctx: &egui::Context) {
        self.paused = settings.source.paused.clone();
        if self.run_automatic_backup(ctx) {
            return;
        }
        let root = store::game_directory(settings);
        if !self.busy() && self.queue.active.is_none() && !self.queue.root_matches(&root) {
            self.queue = crate::download_tasks::Queue::load(&root);
        }
        if self.busy()
            || self.pack_import.is_some()
            || self.game.is_some()
            || self.resume_launch.is_some()
            || self.launch_prompt.is_some()
            || !self.queue.enabled
            || self.queue.error.is_some()
        {
            return;
        }
        if let Some(index) = self
            .queue
            .items
            .iter()
            .position(|i| i.state == crate::download_tasks::State::Queued)
        {
            let item = self.queue.items[index].clone();
            self.queue.items[index].state = crate::download_tasks::State::Running;
            self.queue.active = Some(item.id);
            self.queue.save();
            if self.queue.error.is_some() {
                self.queue.active = None;
                self.queue.items[index].state = crate::download_tasks::State::Queued;
                return;
            }
            self.start_operation(item.operation, settings, ctx);
        }
    }
}

fn execute(
    operation: Operation,
    root: &std::path::Path,
    settings: &Settings,
    d: &Downloader,
) -> Result<Event, String> {
    use super::content::ContentEvent;
    match operation {
        Operation::Repair { plan } => {
            if std::fs::canonicalize(root).map_err(|e| e.to_string())?
                != std::fs::canonicalize(&plan.root).map_err(|e| e.to_string())?
            {
                return Err("修复任务属于其他游戏目录，请切回原目录执行。".into());
            }
            minecraft::health::repair(&plan, settings, d).map(|r| Event::Repaired(Box::new(r)))
        }
        Operation::Game { entry, loader } => {
            let version = match loader {
                Some(loader) => {
                    minecraft::install_loader(root, &entry, &loader, settings.configured_java(), d)?
                }
                None => minecraft::install(root, &entry, d)?,
            };
            Ok(Event::Installed(version))
        }
        Operation::Java { major } => {
            crate::java::install_runtime(major, d).map(Event::JavaInstalled)
        }
        Operation::DownloadMod { version, directory } => {
            let api = Modrinth::new(d.clone());
            api.check_project(&version.project_id, content::ContentKind::Mod)?;
            let fresh = api.version(&version.id)?;
            if fresh.project_id != version.project_id || fresh.files != version.files {
                return Err("资源文件在排队后发生变化，请重新选择。".into());
            }
            if fresh.files.iter().any(|f| f.url.is_empty())
                && !content::manual_cached(root, &fresh)?
            {
                return Ok(Event::Content(ContentEvent::ManualRequired(vec![fresh])));
            }
            content::download_mod_with_cache(&directory, root, &fresh, d)
                .map(|p| Event::Content(ContentEvent::Downloaded(p)))
        }
        Operation::Content {
            mut plan,
            backup,
            pack_instance,
        } => {
            match plan.as_mut() {
                InstallPlan::Mod(p) => p.revalidate(root)?,
                InstallPlan::Resource(p) => p.revalidate(root)?,
                _ => {}
            }
            if let InstallPlan::Pack(p) = plan.as_mut() {
                *p = p.revalidate(root, d)?;
            }
            let manual = match plan.as_ref() {
                InstallPlan::Mod(p) => p.manual_files.as_slice(),
                InstallPlan::Pack(p) => p.manual_files.as_slice(),
                _ => &[],
            };
            let missing = missing_manual(root, manual)?;
            if !missing.is_empty() {
                return Ok(Event::Content(ContentEvent::ManualRequired(missing)));
            }
            if backup {
                let instance = match plan.as_ref() {
                    InstallPlan::Mod(p) => Some(&p.target.instance),
                    InstallPlan::Resource(p) => Some(&p.target.instance),
                    InstallPlan::Remove(p) => Some(&p.target.instance),
                    InstallPlan::Pack(_) => None,
                };
                if let Some(instance) = instance {
                    crate::instances::backup::create(
                        root,
                        instance,
                        &crate::instances::backup::directory(settings),
                        crate::instances::backup::Scope::Instance,
                        true,
                        d,
                    )?;
                }
            }
            let (instance, message) = match *plan {
                InstallPlan::Resource(p) => (
                    content::install_resource(root, &p, d)?,
                    "资源安装完成。".into(),
                ),
                InstallPlan::Mod(p) => (
                    content::install_mods(root, &p, d)?,
                    format!("{} 个模组及依赖安装完成。", p.versions.len()),
                ),
                InstallPlan::Remove(p) => (
                    content::remove_mods(root, &p, d)?,
                    format!(
                        "已卸载 {} 个模组，文件保留在本地回收目录。",
                        p.entries.len()
                    ),
                ),
                InstallPlan::Pack(p) => (
                    content::install_pack_with_id(root, &p, settings, d, &pack_instance)?,
                    format!("整合包 {} 安装完成，可在开始页启动。", p.name),
                ),
            };
            Ok(Event::Content(ContentEvent::Installed(instance, message)))
        }
        Operation::UpdatePack { plan } => {
            let mut plan = *plan;
            plan.next = plan.next.revalidate(root, d)?;
            let missing = missing_manual(root, &plan.next.manual_files)?;
            if !missing.is_empty() {
                return Ok(Event::Content(ContentEvent::ManualRequired(missing)));
            }
            content::install_update(root, &plan, settings, d)
                .map(|i| Event::Pack(pack_updates::PackEvent::Updated(Box::new(i))))
        }
    }
}

fn missing_manual(
    root: &std::path::Path,
    versions: &[content::ContentVersion],
) -> Result<Vec<content::ContentVersion>, String> {
    let mut missing = Vec::new();
    for version in versions {
        if !content::manual_cached(root, version)? {
            missing.push(version.clone());
        }
    }
    Ok(missing)
}

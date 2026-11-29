use super::*;

impl GameService {
    pub fn check_health(
        &mut self,
        instance: &crate::instances::Instance,
        settings: &Settings,
        ctx: &egui::Context,
    ) {
        if self.busy() || self.game.is_some() {
            return;
        }
        self.begin(Task::Content);
        self.health_open = true;
        self.health_report = None;
        self.progress.stage = "检查实例运行环境与文件完整性".into();
        let (instance, settings, sender, context, cancel) = (
            instance.clone(),
            settings.clone(),
            self.sender.clone(),
            ctx.clone(),
            self.cancel.clone(),
        );
        std::thread::spawn(move || {
            let result =
                Downloader::new(settings.source.clone(), cancel, reporter(&sender, &context))
                    .and_then(|d| {
                        minecraft::health::inspect(
                            &store::game_directory(&settings),
                            &instance,
                            &settings,
                            &d,
                        )
                    });
            send(
                &sender,
                &context,
                match result {
                    Ok(r) => Event::Health(Box::new(r)),
                    Err(e) => Event::Failed(e),
                },
            );
        });
    }

    pub fn repair_health(&mut self, settings: &Settings, ctx: &egui::Context, launch: bool) {
        if self.busy() || self.game.is_some() {
            return;
        }
        let Some(report) = self.health_report.as_ref() else {
            return;
        };
        if !report.repairable() {
            return;
        }
        self.repair_launch = launch.then(|| report.plan.instance.id.clone());
        self.start_operation(
            crate::download_tasks::Operation::Repair {
                plan: Box::new(report.plan.clone()),
            },
            settings,
            ctx,
        );
    }
}

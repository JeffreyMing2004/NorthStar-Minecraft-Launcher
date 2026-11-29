use crate::{app::NsclApp, store};

pub fn show(ctx: &egui::Context, app: &mut NsclApp) {
    if !app.service.health_open {
        return;
    }
    let report = app.service.health_report.clone();
    let editable = !app.service.busy() && app.service.game.is_none();
    let mut recheck = false;
    let mut repair = None;
    let open = crate::accessibility::dialog(ctx, "实例检查与修复", 650.0, |ui| {
        if let Some(report) = &report {
            ui.strong(&report.plan.instance.name);
            egui::ScrollArea::vertical()
                .max_height(330.0)
                .show(ui, |ui| {
                    for check in &report.checks {
                        ui.group(|ui| {
                            ui.strong(format!(
                                "{} · {}",
                                check.title,
                                if check.passed {
                                    "通过"
                                } else {
                                    "需要处理"
                                }
                            ));
                            ui.label(&check.detail);
                        });
                    }
                    for warning in &report.warnings {
                        ui.label(warning);
                    }
                });
            if report.repairable() {
                ui.separator();
                if report.plan.repair_runtime {
                    ui.label("修复将重新校验并补齐当前游戏版本、加载器及资源文件。");
                }
                if let Some(major) = report.plan.java_major {
                    ui.label(format!(
                        "修复将安装 Java {major} 并为此实例选用该运行环境。"
                    ));
                }
                ui.label("模组冲突、内存及目录权限问题可按检查结果手动处理。");
                ui.add_enabled_ui(editable, |ui| {
                    ui.horizontal_wrapped(|ui| {
                        if ui.button("一键修复").clicked() {
                            repair = Some(false);
                        }
                        if ui.button("修复后启动").clicked() {
                            repair = Some(true);
                        }
                    });
                });
            }
            if ui
                .add_enabled(editable, egui::Button::new("重新检查"))
                .clicked()
            {
                recheck = true;
            }
            if report.ready()
                && ui
                    .add_enabled(editable, egui::Button::new("启动此实例"))
                    .clicked()
            {
                app.service.selected = report.plan.instance.id.clone();
                app.service.health_open = false;
                app.service.launch(&app.settings, &app.accounts, ctx);
            }
        }
        if app.service.busy() {
            ui.spinner();
            ui.label(&app.service.progress.stage);
            if ui.button("取消任务").clicked() {
                app.service.cancel();
            }
        }
        if !app.service.notice.is_empty() {
            ui.label(&app.service.notice);
        }
    });
    if !open {
        app.service.health_open = false;
    }
    if let Some(launch) = repair {
        app.service.repair_health(&app.settings, ctx, launch);
    }
    if recheck && let Some(report) = report {
        let current = crate::instances::list(&store::game_directory(&app.settings))
            .into_iter()
            .find(|i| i.id == report.plan.instance.id);
        if let Some(instance) = current {
            app.service.check_health(&instance, &app.settings, ctx);
        }
    }
    if !app.service.health_open {
        crate::accessibility::finish_dialog(ctx, "实例检查与修复");
    }
}

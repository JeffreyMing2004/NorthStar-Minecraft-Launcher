use crate::{
    app::{self, NsclApp},
    content::ContentKind,
    pages::{download_button, download_status_height, input_focus, input_frame, task_status},
    project_icons::Logo,
    service::ContentPlan,
    theme,
};
use egui::{Align, FontId, Pos2, Rect, RichText, Sense, Stroke, Ui, UiBuilder, Vec2};

/// Browse content with an optional instance target for mod installation.
pub fn show(ui: &mut Ui, app: &mut NsclApp) {
    let kind = if app.category == 1 {
        ContentKind::Modpack
    } else {
        ContentKind::Mod
    };
    app.service.content_browse(kind);
    if kind == ContentKind::Mod {
        install_target(ui, app);
        if matches!(app.service.content.plan, Some(ContentPlan::Mod(_))) {
            crate::instance_mods::plan(ui, app, app.service.game.is_none());
            task_status(ui, app);
            return;
        }
    }
    if app.service.content.project.is_some() {
        versions(ui, app, kind);
    } else {
        catalog(ui, app, kind);
    }
}

fn install_target(ui: &mut Ui, app: &mut NsclApp) {
    use crate::service::content::ContentMode;
    let previous = app.service.content.target.clone();
    let mut selected = if app.service.content.mode == ContentMode::DownloadInstance {
        previous.clone()
    } else {
        String::new()
    };
    let label = app
        .service
        .instances
        .iter()
        .find(|i| i.id == selected)
        .map(|i| i.name.as_str())
        .unwrap_or("仅下载文件");
    ui.add_enabled_ui(!app.service.busy(), |ui| {
        ui.horizontal_wrapped(|ui| {
            ui.label("安装目标");
            egui::ComboBox::from_id_salt("download-install-target")
                .selected_text(label)
                .width(260.0)
                .show_ui(ui, |ui| {
                    ui.selectable_value(&mut selected, String::new(), "仅下载文件");
                    for instance in &app.service.instances {
                        if app
                            .service
                            .installed
                            .iter()
                            .any(|v| v.id == instance.version_id && v.loader.is_some())
                        {
                            ui.selectable_value(&mut selected, instance.id.clone(), &instance.name);
                        }
                    }
                });
        });
    });
    if selected != previous {
        let state = &mut app.service.content;
        state.mode = if selected.is_empty() {
            ContentMode::Download
        } else {
            ContentMode::DownloadInstance
        };
        state.target = selected;
        state.results = Default::default();
        state.searched = false;
        state.project = None;
        state.versions.clear();
        state.plan = None;
        state.backup_before_change = true;
    }
    if app.service.content.mode == ContentMode::DownloadInstance {
        app::hint(ui, "按目标实例筛选兼容版本，安装前可检查依赖方案。");
    }
    ui.add_space(10.0);
}

fn catalog(ui: &mut Ui, app: &mut NsclApp, kind: ContentKind) {
    provider(ui, app);
    let mut search = false;
    ui.add_enabled_ui(!app.service.busy(), |ui| {
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 18.0;
            let response = ui.add(
                egui::TextEdit::singleline(&mut app.service.content.query)
                    .font(FontId::proportional(14.0))
                    .frame(input_frame())
                    .margin(Vec2::new(14.0, 10.0))
                    .hint_text(format!(
                        "搜索 {} {}",
                        app.service.content.provider.label(),
                        kind.label()
                    ))
                    .desired_width((ui.available_width() - 132.0).max(180.0)),
            );
            input_focus(ui, &response);
            search = download_button(ui, "搜索", true)
                || (response.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)));
        });
    });
    if search {
        app.service.content_search(0, &app.settings, ui.ctx());
    }
    ui.add_space(14.0);
    let height = (ui.available_height() - download_status_height(app) - 46.0).max(0.0);
    let hits = app.service.content.results.hits.clone();
    list_area(ui, height, |ui| {
        if hits.is_empty() {
            if height >= 50.0 {
                ui.add_space(((height - 50.0) * 0.5).max(0.0));
                ui.vertical_centered(|ui| {
                    app::body(
                        ui,
                        if app.service.busy() {
                            "正在获取资源……"
                        } else if app.service.content.searched {
                            "没有匹配的资源，请调整关键词。"
                        } else {
                            "输入关键词后搜索，留空可浏览热门资源。"
                        },
                    );
                    app::hint(
                        ui,
                        match kind {
                            ContentKind::Mod => {
                                "选择安装目标后，可按实例版本筛选并安装模组及依赖。"
                            }
                            ContentKind::Modpack => "整合包会安装为独立实例。",
                            _ => "根据当前实例的 Minecraft 版本筛选，安装后在游戏内启用。",
                        },
                    );
                });
            }
            return;
        }
        ui.spacing_mut().item_spacing.y = 10.0;
        egui::ScrollArea::vertical()
            .id_salt("content-projects")
            .max_height(height)
            .min_scrolled_height(0.0)
            .auto_shrink([false, false])
            .show_rows(ui, 82.0, hits.len(), |ui, range| {
                for index in range {
                    let project = &hits[index];
                    let logo = app.project_icons.get(ui.ctx(), project.icon_url.as_deref());
                    if ui
                        .push_id(&project.project_id, |ui| {
                            row(
                                ui,
                                &project.title,
                                &project.description,
                                &format!(
                                    "{} · {} 次下载 · {}",
                                    project.author,
                                    project.downloads,
                                    app.service.content.provider.label()
                                ),
                                "查看版本",
                                !app.service.busy(),
                                Some(logo),
                            )
                        })
                        .inner
                    {
                        app.service
                            .content_versions(project.clone(), &app.settings, ui.ctx());
                    }
                }
            });
    });
    ui.add_space(8.0);
    ui.horizontal(|ui| {
        let page = &app.service.content.results;
        let (offset, total) = (page.offset, page.total_hits);
        if download_button(ui, "上一页", offset > 0 && !app.service.busy()) {
            app.service
                .content_search(offset.saturating_sub(20), &app.settings, ui.ctx());
        }
        if download_button(ui, "下一页", offset + 20 < total && !app.service.busy()) {
            app.service
                .content_search(offset + 20, &app.settings, ui.ctx());
        }
        app::hint(ui, &format!("{} 条结果 · 第 {} 页", total, offset / 20 + 1));
    });
    if let Some(path) = app.service.content.downloaded.clone() {
        ui.add_space(10.0);
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 18.0;
            ui.add(
                egui::Label::new(
                    RichText::new(format!("已下载：{}", path.display()))
                        .size(11.0)
                        .color(theme::hint()),
                )
                .truncate(),
            )
            .on_hover_text(path.to_string_lossy());
            if download_button(ui, "打开下载目录", true) {
                let directory = path.parent().map(std::path::Path::to_path_buf);
                if let Some(directory) = directory
                    && let Err(error) = open::that_detached(directory).map_err(|e| e.to_string())
                {
                    app.service.error = Some(error);
                }
            }
        });
    }
    task_status(ui, app);
}

fn versions(ui: &mut Ui, app: &mut NsclApp, kind: ContentKind) {
    let Some(project) = app.service.content.project.clone() else {
        return;
    };
    let mut back = false;
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 18.0;
        back = download_button(ui, "返回搜索", !app.service.busy());
        let logo = app.project_icons.get(ui.ctx(), project.icon_url.as_deref());
        let (rect, _) = ui.allocate_exact_size(Vec2::splat(36.0), Sense::hover());
        logo.paint(ui, rect, &project.title);
        ui.add(
            egui::Label::new(
                RichText::new(&project.title)
                    .size(19.0)
                    .color(theme::heading()),
            )
            .truncate(),
        );
    });
    if back {
        app.service.content.project = None;
        app.service.content.versions.clear();
        return;
    }
    ui.add_space(12.0);
    app::hint(
        ui,
        if kind == ContentKind::Mod
            && app.service.content.mode == crate::service::content::ContentMode::Download
        {
            "列出全部发布版本；下载后把 JAR 放入任意实例的 mods 目录，或在版本管理中按实例安装。"
        } else if kind == ContentKind::Mod {
            "选择与目标实例兼容的版本，确认依赖后安装。"
        } else if kind != ContentKind::Modpack {
            "选择与目标实例兼容的资源版本，安装后在游戏内启用。"
        } else {
            "选择发布版本，检查整合包要求后创建独立实例。"
        },
    );
    ui.add_space(14.0);
    let height = (ui.available_height() - download_status_height(app)).max(0.0);
    let versions = app.service.content.versions.clone();
    list_area(ui, height, |ui| {
        if versions.is_empty() {
            if height >= 30.0 {
                app::body(
                    ui,
                    if app.service.busy() {
                        "正在获取发布版本……"
                    } else {
                        "没有可下载的发布版本。"
                    },
                );
            }
            return;
        }
        ui.spacing_mut().item_spacing.y = 10.0;
        egui::ScrollArea::vertical()
            .id_salt("content-versions")
            .max_height(height)
            .min_scrolled_height(0.0)
            .auto_shrink([false, false])
            .show_rows(ui, 82.0, versions.len(), |ui, range| {
                for index in range {
                    let version = &versions[index];
                    let release = match version.version_type.as_str() {
                        "release" => "正式版",
                        "beta" => "Beta",
                        _ => "Alpha",
                    };
                    if ui
                        .push_id(&version.id, |ui| {
                            row(
                                ui,
                                &version.name,
                                &format!(
                                    "Minecraft {} · {}",
                                    version.game_versions.join(", "),
                                    version.loaders.join(" / ")
                                ),
                                &format!(
                                    "{} · {} · {}",
                                    version.version_number,
                                    release,
                                    version.date_published.get(..10).unwrap_or("")
                                ),
                                if kind == ContentKind::Mod
                                    && app.service.content.mode
                                        == crate::service::content::ContentMode::Download
                                {
                                    "下载"
                                } else {
                                    "查看方案"
                                },
                                !app.service.busy(),
                                None,
                            )
                        })
                        .inner
                    {
                        if kind == ContentKind::Mod
                            && app.service.content.mode
                                == crate::service::content::ContentMode::Download
                        {
                            app.service
                                .content_download(version.clone(), &app.settings, ui.ctx());
                        } else {
                            app.service
                                .content_preview(version.clone(), &app.settings, ui.ctx());
                        }
                    }
                }
            });
    });
    task_status(ui, app);
}

pub fn plan(ui: &mut Ui, app: &mut NsclApp) {
    if app.service.content.download_pack_plan().is_none() {
        return;
    }
    let mut back = false;
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 18.0;
        back = download_button(ui, "返回资源", !app.service.busy());
        if let Some(project) = &app.service.content.project {
            let logo = app.project_icons.get(ui.ctx(), project.icon_url.as_deref());
            let (rect, _) = ui.allocate_exact_size(Vec2::splat(36.0), Sense::hover());
            logo.paint(ui, rect, &project.title);
        }
        app::heading(ui, "确认安装方案");
        if ui.button("下载任务中心").clicked() {
            app.tasks_open = true;
        }
    });
    if back {
        app.service.content.plan = None;
        return;
    }
    ui.add_space(16.0);
    if !app.service.content.manual_required.is_empty() && ui.button("查看并补齐缺失文件").clicked()
    {
        app.service.content.show_manual = true;
    }
    let height = (ui.available_height() - download_status_height(app) - 90.0).max(0.0);
    let busy = app.service.busy();
    let mut include_optional = None;
    list_area(ui, height, |ui| {
        egui::ScrollArea::vertical().id_salt("content-plan").max_height(height).min_scrolled_height(0.0).auto_shrink([false,false]).show(ui,|ui| {
            ui.spacing_mut().item_spacing.y=10.0;
            let Some(ContentPlan::Pack(plan)) = &app.service.content.plan else { return };
            ui.label(RichText::new(plan.label()).color(theme::body_text()).size(16.0));
            app::body(ui,"安装到新的独立实例，自动准备整合包要求的游戏和加载器。");
            if plan.optional_files>0 {
                let mut choice = plan.include_optional;
                ui.add_enabled_ui(!busy,|ui|{
                    if ui.checkbox(&mut choice,format!("包含 {} 个可选客户端文件",plan.optional_files)).changed() {include_optional=Some(choice);}
                });
            }
            app::body(ui,&format!("{} 个下载文件 · {} 个配置及附带文件",plan.download_count(),plan.override_count()));
            app::hint(ui,"仅安装客户端需要的文件；不会覆盖现有实例。兼容性依据整合包清单，启动时仍可能受到第三方模组组合影响。");
        });
    });
    if let (Some(choice), Some(ContentPlan::Pack(plan))) =
        (include_optional, &mut app.service.content.plan)
    {
        plan.include_optional = choice;
    }
    ui.add_space(16.0);
    ui.separator();
    ui.add_space(12.0);
    if app.service.game.is_some() {
        app::hint(ui, "请先退出当前游戏，再修改资源。");
    }
    ui.add_enabled_ui(app.service.game.is_none(), |ui| {
        if app::primary_button(ui, "安装整合包") && !app.blocked(ui.ctx(), "安装整合包") {
            app.service.content_install_pack(&app.settings, ui.ctx());
        }
        if ui.button("加入安装队列").clicked() {
            app.service.content_enqueue(&app.settings);
            app.tasks_open = true;
        }
    });
    task_status(ui, app);
}

pub fn provider(ui: &mut Ui, app: &mut NsclApp) {
    if matches!(
        app.service.content.kind,
        ContentKind::ResourcePack | ContentKind::Shader
    ) {
        return;
    }
    ui.add_enabled_ui(!app.service.busy(), |ui| {
        ui.horizontal(|ui| {
            ui.label("内容来源");
            for source in [
                crate::content::Provider::Modrinth,
                crate::content::Provider::CurseForge,
            ] {
                if ui
                    .add_enabled_ui(source.available(), |ui| {
                        ui.selectable_value(
                            &mut app.service.content.provider,
                            source,
                            source.label(),
                        )
                    })
                    .inner
                    .on_disabled_hover_text(source.unavailable_hint().unwrap_or_default())
                    .changed()
                {
                    app.service.content.results = Default::default();
                    app.service.content.searched = false;
                    app.service.content.project = None;
                }
            }
        });
    });
    if let Some(hint) = crate::content::Provider::CurseForge.unavailable_hint() {
        app::hint(ui, hint);
    }
}

pub fn resource_browser(ui: &mut Ui, app: &mut NsclApp, kind: ContentKind) {
    if ui
        .add_enabled(!app.service.busy(), egui::Button::new("返回本地资源"))
        .clicked()
    {
        app.service.content.adding = false;
        app.service.content.plan = None;
        return;
    }
    if let Some(ContentPlan::Resource(plan)) = app.service.content.plan.clone() {
        app::heading(ui, "确认资源安装方案");
        ui.label(plan.target.label());
        ui.label(format!(
            "{} · {}",
            plan.version.name, plan.version.version_number
        ));
        egui::ScrollArea::vertical()
            .max_height(200.0)
            .show(ui, |ui| {
                ui.label(&plan.version.changelog);
            });
        if ui
            .add_enabled(
                !app.service.busy() && app.service.game.is_none(),
                egui::Button::new("安装或更新资源"),
            )
            .clicked()
        {
            app.service.content_install(&app.settings, ui.ctx());
        }
        if ui
            .add_enabled(!app.service.busy(), egui::Button::new("返回版本列表"))
            .clicked()
        {
            app.service.content.plan = None;
        }
        if ui
            .add_enabled(!app.service.busy(), egui::Button::new("加入安装队列"))
            .clicked()
        {
            app.service.content_enqueue(&app.settings);
            app.tasks_open = true;
        }
        task_status(ui, app);
        return;
    }
    if app.service.content.project.is_some() {
        versions(ui, app, kind);
    } else {
        catalog(ui, app, kind);
    }
}

fn list_area(ui: &mut Ui, height: f32, add: impl FnOnce(&mut Ui)) {
    ui.allocate_ui_with_layout(
        Vec2::new(ui.available_width(), height),
        egui::Layout::top_down(Align::Min),
        |ui| {
            ui.set_min_height(height);
            add(ui);
        },
    );
}

fn row(
    ui: &mut Ui,
    title: &str,
    description: &str,
    meta: &str,
    action: &str,
    enabled: bool,
    logo: Option<Logo>,
) -> bool {
    let (rect, _) = ui.allocate_exact_size(Vec2::new(ui.available_width(), 82.0), Sense::hover());
    ui.painter().rect_filled(rect, 10.0, theme::topbar_bg());
    ui.painter().rect_stroke(
        rect,
        10.0,
        Stroke::new(1.0, theme::card_border()),
        egui::StrokeKind::Inside,
    );
    let text_offset = if let Some(logo) = logo {
        logo.paint(
            ui,
            Rect::from_min_size(rect.min + Vec2::new(16.0, 13.0), Vec2::splat(56.0)),
            title,
        );
        88.0
    } else {
        16.0
    };
    let mut info = ui.new_child(UiBuilder::new().max_rect(Rect::from_min_max(
        rect.min + Vec2::new(text_offset, 10.0),
        Pos2::new(rect.right() - 132.0, rect.bottom() - 8.0),
    )));
    info.spacing_mut().item_spacing.y = 4.0;
    info.add(
        egui::Label::new(
            RichText::new(title)
                .size(15.0)
                .color(theme::heading())
                .family(theme::bold_family()),
        )
        .truncate(),
    );
    info.add(
        egui::Label::new(RichText::new(description).size(12.0).color(theme::muted())).truncate(),
    );
    info.add(egui::Label::new(RichText::new(meta).size(11.0).color(theme::hint())).truncate());
    let mut button = ui.new_child(UiBuilder::new().max_rect(Rect::from_min_size(
        Pos2::new(
            rect.right() - 114.0,
            rect.center().y - theme::CONTROL_HEIGHT / 2.0,
        ),
        Vec2::new(96.0, theme::CONTROL_HEIGHT),
    )));
    download_button(&mut button, action, enabled)
}

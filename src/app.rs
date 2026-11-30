use crate::{pages, store::Settings, theme};
use egui::{Color32, Context, CornerRadius, RichText, Sense, Ui, UiBuilder, Vec2, ViewportCommand};

#[derive(Clone, Copy, PartialEq)]
pub enum Page {
    Home,
    Instances,
    Account,
    Downloads,
    Multiplayer,
    Settings,
    About,
}

impl Page {
    pub const ALL: [Page; 6] = [
        Page::Home,
        Page::Account,
        Page::Downloads,
        Page::Multiplayer,
        Page::Settings,
        Page::About,
    ];
    /// 顶栏实际显示的页签。隐藏联机时少一项，入口挪到「更多」。
    pub fn navigation(hide_multiplayer: bool) -> Vec<Page> {
        Self::ALL
            .iter()
            .copied()
            .filter(|page| !(hide_multiplayer && *page == Page::Multiplayer))
            .collect()
    }
    pub fn title(self) -> &'static str {
        match self {
            Page::Home => "开始",
            Page::Instances => "实例管理",
            Page::Account => "账号",
            Page::Downloads => "下载",
            Page::Multiplayer => "联机",
            Page::Settings => "设置",
            Page::About => "更多",
        }
    }
    fn icon(self) -> theme::Icon {
        match self {
            Page::Home => theme::Icon::Play,
            Page::Instances => theme::Icon::Folder,
            Page::Account => theme::Icon::User,
            Page::Downloads => theme::Icon::Download,
            Page::Multiplayer => theme::Icon::Network,
            Page::Settings => theme::Icon::Settings,
            Page::About => theme::Icon::More,
        }
    }
}

pub struct NsclApp {
    pub migration: crate::migration_ui::Dialog,
    pub manual_path: String,
    pub tasks_open: bool,
    closing: bool,
    pub queue_version: String,
    pub shortcuts_help: bool,
    pub quick_start: Option<String>,
    pub external_login: crate::external_auth_ui::View,
    pub page: Page,
    pub category: usize,
    pub account_tab: u8,
    pub offline_name: String,
    pub new_game_directory: String,
    pub download: crate::download_flow::DownloadFlow,
    pub settings: Settings,
    pub memory_input: String,
    pub save_status: String,
    pub service: crate::service::GameService,
    pub project_icons: crate::project_icons::ProjectIcons,
    pub skin: crate::skin_ui::SkinView,
    pub capes: crate::cape_ui::CapeView,
    pub banner: crate::banner::BannerView,
    pub updates: crate::update_service::UpdateService,
    pub log_view: Option<crate::log_ui::Viewer>,
    pub force_stop_confirm: bool,
    pub log_export_status: String,
    pub accounts: crate::account_service::AccountService,
    pub instance_browser: crate::instance_ui::BrowserState,
    pub instance_icons: crate::instance_icons::InstanceIcons,
    pub instance_edit: Option<crate::instances::Instance>,
    pub instance_memory: String,
    pub new_instance_name: String,
    pub new_instance_version: String,
    pub archive_confirm: Option<crate::instances::Instance>,
    pub instance_status: String,
    pub multiplayer: crate::multiplayer_ui::MultiplayerPage,
    /// 服主分发的 nscl-server.json；没有就是普通启动器。
    pub server: Option<crate::server_profile::Loaded>,
    pub server_error: Option<String>,
    pub ysm: crate::ysm_ui::Viewer,
    pub(crate) toast: Option<Toast>,
    #[cfg(debug_assertions)]
    pub screenshot_pending: bool,
}

/// 后台任务进行中的操作提示，显示在当前窗口底部并自动消失。
pub(crate) struct Toast {
    pub(crate) text: String,
    pub(crate) until: f64,
}

impl NsclApp {
    pub fn new() -> Self {
        let (settings, load_error) = crate::store::load();
        #[cfg(debug_assertions)]
        let settings = {
            let mut settings = settings;
            if let Some(path) = std::env::var_os("NSCL_PREVIEW_GAME_DIR") {
                settings.game_directory = path.to_string_lossy().into_owned();
            }
            settings
        };
        let mut settings = settings;
        let startup = nscl::shortcuts::parse(std::env::args_os().skip(1)).unwrap_or_default();
        if let Some(root) = startup.root {
            settings.game_directory = root.to_string_lossy().into_owned();
        }
        // 服主的配置可能在程序目录，也可能在游戏目录；顺便把默认实例选上。
        let (server, server_error) =
            crate::server_profile::load(std::path::Path::new(&settings.game_directory));
        if let Some(loaded) = &server
            && settings.selected_instance.is_empty()
        {
            let wanted = loaded.profile.instance.trim();
            if !wanted.is_empty() {
                let root = crate::store::game_directory(&settings);
                if let Some(found) = nscl::instances::list(&root)
                    .into_iter()
                    .find(|instance| instance.name == wanted || instance.id == wanted)
                {
                    settings.selected_instance = found.id;
                }
            }
        }
        let accounts = crate::account_service::AccountService::new();
        settings.online_mode = accounts.list.current().is_some_and(|a| a.uses_auth());
        let service = crate::service::GameService::new(&settings);
        Self {
            migration: Default::default(),
            manual_path: String::new(),
            tasks_open: false,
            closing: false,
            queue_version: String::new(),
            shortcuts_help: false,
            quick_start: startup.instance,
            external_login: Default::default(),
            page: initial_page(),
            category: 0,
            account_tab: 0,
            offline_name: String::new(),
            new_game_directory: String::new(),
            download: crate::download_flow::DownloadFlow::default(),
            memory_input: settings.memory.to_string(),
            settings,
            save_status: load_error.unwrap_or_default(),
            service,
            project_icons: crate::project_icons::ProjectIcons::new(
                crate::store::settings_path()
                    .with_file_name("cache")
                    .join("project-icons"),
            ),
            skin: crate::skin_ui::SkinView::new(),
            capes: crate::cape_ui::CapeView::new(),
            banner: crate::banner::BannerView::new(),
            updates: crate::update_service::UpdateService::new(),
            log_view: {
                #[cfg(debug_assertions)]
                {
                    std::env::var_os("NSCL_PREVIEW_LOG")
                        .map(|path| crate::log_ui::Viewer::new(path.into()))
                }
                #[cfg(not(debug_assertions))]
                {
                    None
                }
            },
            force_stop_confirm: false,
            log_export_status: String::new(),
            accounts,
            instance_browser: crate::instance_ui::BrowserState::default(),
            instance_icons: crate::instance_icons::InstanceIcons::default(),
            instance_edit: None,
            instance_memory: String::new(),
            new_instance_name: String::new(),
            new_instance_version: String::new(),
            archive_confirm: None,
            instance_status: String::new(),
            multiplayer: crate::multiplayer_ui::MultiplayerPage::default(),
            server,
            server_error,
            ysm: crate::ysm_ui::Viewer::default(),
            toast: None,
            #[cfg(debug_assertions)]
            screenshot_pending: std::env::var_os("NSCL_SCREENSHOT").is_some(),
        }
    }
}

impl NsclApp {
    /// 联机入口是否收起：设置里勾了，或服主的配置里写了。
    pub fn multiplayer_hidden(&self) -> bool {
        self.settings.hide_multiplayer
            || self
                .server
                .as_ref()
                .is_some_and(|loaded| loaded.profile.hide_multiplayer)
    }

    /// 后台任务或运行中的游戏会挡住部分操作。这时控件仍可点击，只是给出明确提示，
    /// 而不是整片置灰让人以为界面卡死。返回 true 表示当前操作被拦下了。
    pub fn blocked(&mut self, ctx: &Context, action: &str) -> bool {
        if self.service.game.is_some() {
            self.toast(ctx, format!("游戏还在跑，不能{action}。先退出游戏。"));
            return true;
        }
        if !self.service.busy() {
            return false;
        }
        let stage = self.service.progress.stage.trim().to_owned();
        let text = if stage.is_empty() {
            format!("任务进行中，暂时无法{action}。可在下载任务中心查看进度或取消。")
        } else {
            format!("{stage}，暂时无法{action}。可在下载任务中心查看进度或取消。")
        };
        self.toast(ctx, text);
        true
    }

    pub fn toast(&mut self, ctx: &Context, text: impl Into<String>) {
        self.toast = Some(Toast {
            text: text.into(),
            until: ctx.input(|i| i.time) + 4.5,
        });
    }

    fn render_toast(&mut self, ctx: &Context) {
        let Some(toast) = &self.toast else {
            return;
        };
        if ctx.input(|i| i.time) >= toast.until {
            self.toast = None;
            return;
        }
        let text = toast.text.clone();
        egui::Area::new(egui::Id::unique("nscl-toast"))
            .order(egui::Order::Tooltip)
            .anchor(egui::Align2::CENTER_BOTTOM, [0.0, -54.0])
            .interactable(false)
            .show(ctx, |ui| {
                egui::Frame::NONE
                    .fill(theme::topbar_bg())
                    .stroke(egui::Stroke::new(1.0, theme::badge_border()))
                    .corner_radius(10.0)
                    .inner_margin(egui::Margin::symmetric(16, 12))
                    .show(ui, |ui| {
                        ui.set_max_width(560.0);
                        ui.horizontal(|ui| {
                            ui.spacing_mut().item_spacing.x = 10.0;
                            let (rect, _) =
                                ui.allocate_exact_size(Vec2::splat(8.0), Sense::hover());
                            ui.painter()
                                .circle_filled(rect.center(), 3.5, theme::accent());
                            ui.add(
                                egui::Label::new(
                                    RichText::new(text).size(12.5).color(theme::body_text()),
                                )
                                .wrap(),
                            );
                        });
                    });
            });
        ctx.request_repaint_after(std::time::Duration::from_millis(250));
    }
}

impl NsclApp {
    pub(crate) fn accessibility(&mut self, ctx: &egui::Context) {
        let modal = ctx.memory(|m| m.top_modal_layer().is_some());
        if ctx.input_mut(|i| i.consume_key(egui::Modifiers::NONE, egui::Key::F1)) {
            if self.shortcuts_help {
                self.shortcuts_help = false;
                crate::accessibility::finish_dialog(ctx, "键盘操作");
            } else if !modal {
                self.shortcuts_help = true;
            }
        }
        if ctx.input_mut(|i| i.consume_key(egui::Modifiers::CTRL, egui::Key::Num0)) {
            self.settings.appearance.scale = 1.0;
        }
        // 编号固定（用户记的是这一套），联机收起时 Ctrl+5 就不再生效。
        for (key, page) in [
            (egui::Key::Num1, Page::Home),
            (egui::Key::Num2, Page::Instances),
            (egui::Key::Num3, Page::Account),
            (egui::Key::Num4, Page::Downloads),
            (egui::Key::Num5, Page::Multiplayer),
            (egui::Key::Num6, Page::Settings),
        ] {
            if page == Page::Multiplayer && self.multiplayer_hidden() {
                continue;
            }
            if !modal
                && !self.shortcuts_help
                && ctx.input_mut(|i| i.consume_key(egui::Modifiers::CTRL, key))
            {
                self.page = page;
            }
        }
        theme::apply_appearance(ctx, &self.settings.appearance);
        if self.shortcuts_help {
            self.shortcuts_help = crate::accessibility::dialog(ctx, "键盘操作", 600.0, |ui| {
                let mut keys = vec!["Ctrl+1 开始", "Ctrl+2 实例", "Ctrl+3 账号", "Ctrl+4 下载"];
                if !self.multiplayer_hidden() {
                    keys.push("Ctrl+5 联机");
                }
                keys.push("Ctrl+6 设置");
                ui.label(keys.join(" · "));
                ui.label("Tab / Shift+Tab 移动焦点；Enter / 空格激活控件；Esc 关闭弹窗；Ctrl+0 恢复 100% 缩放；F1 显示/隐藏本窗口。");
            });
        }
    }
}
impl eframe::App for NsclApp {
    fn ui(&mut self, ui: &mut Ui, _frame: &mut eframe::Frame) {
        let ctx = ui.ctx().clone();
        if ctx.input(|i| i.viewport().close_requested()) && self.service.work_pending() {
            ctx.send_viewport_cmd(ViewportCommand::CancelClose);
            self.closing = true;
            self.service.queue.enabled = false;
            self.service.cancel();
        }
        if self.closing {
            self.service.poll(&self.settings);
            self.service.run_automatic_backup(&ctx);
            self.service.resume_launch = None;
            self.service.pending_java_launch = None;
            if self.service.work_pending() {
                ui.centered_and_justified(|ui| {
                    ui.label("正在保存任务状态…");
                });
                ctx.request_repaint_after(std::time::Duration::from_millis(100));
            } else {
                ctx.send_viewport_cmd(ViewportCommand::Close);
            }
            return;
        }
        self.accessibility(&ctx);
        self.updates.poll();
        if self.settings.check_updates && !self.updates.started {
            self.updates.check(&ctx);
        }
        self.handle_pack_drop(&ctx);
        self.handle_resource_drop(&ctx);
        #[cfg(debug_assertions)]
        if std::env::var_os("NSCL_SCREENSHOT").is_some()
            && ctx.input(|input| input.key_pressed(egui::Key::F12))
        {
            self.screenshot_pending = true;
        }
        let previous_instance = self.service.selected.clone();
        let previous_log = self.service.last_log.clone();
        self.service.poll(&self.settings);
        if let Some(id) = self.service.deleted_instance.take() {
            if self.instance_browser.selected == id {
                self.instance_browser.selected = self.service.selected.clone();
                self.instance_browser.tab = crate::instance_ui::DetailTab::Overview;
                self.instance_browser.files = Default::default();
                self.instance_browser.media = Default::default();
            }
            self.instance_browser.delete = None;
            crate::accessibility::finish_dialog(&ctx, "删除实例确认");
            self.instance_browser.invalidate_archives();
            self.instance_icons.clear();
            self.instance_status = self.service.notice.clone();
            self.remember_instance();
        }
        if let Some(id) = self.quick_start.take() {
            self.service.selected = id;
            self.service.launch(&self.settings, &self.accounts, &ctx);
        }
        self.service.run_queue(&self.settings, &ctx);
        crate::migration_ui::show(&ctx, self);
        if self.log_view.is_some() && previous_log != self.service.last_log {
            self.open_log();
        }
        if std::mem::take(&mut self.service.show_diagnostics) {
            self.open_log();
        }
        if previous_instance != self.service.selected {
            self.remember_instance();
        }
        self.accounts.poll(&mut self.settings, &ctx);
        crate::external_auth_ui::poll(self);
        self.multiplayer.poll(self.accounts.list.current());
        self.multiplayer.detect_program(
            &self.settings.frpc_path,
            &nscl::multiplayer::frpc::download::directory(),
            &ctx,
        );
        if let Some(path) = self.multiplayer.take_program() {
            let path = path.to_string_lossy().into_owned();
            if self.settings.frpc_path != path {
                self.settings.frpc_path = path;
                if let Err(error) = crate::store::save(&self.settings) {
                    self.save_status = error;
                }
            }
        }
        if self.page != Page::Multiplayer {
            self.multiplayer.leave();
        }
        self.skin.sync(
            &mut self.accounts,
            self.settings.online_mode,
            self.settings.littleskin_skins,
            &ctx,
        );
        self.capes.sync(
            &mut self.accounts,
            self.settings.online_mode,
            self.settings.littleskin_skins,
            self.page == Page::Account && self.account_tab == 2,
            &ctx,
        );
        self.banner.sync(&self.settings.appearance.banner, &ctx);
        if let Some(session) = self.service.renewed_session.take() {
            self.accounts.accept(session);
        }
        if let Some(session) = self.service.renewed_external.take() {
            self.accounts.accept_external(session);
        }
        if let Some(error) = self.accounts.error.take() {
            self.service.error = Some(error);
        }
        pages::instance_windows(&ctx, self);
        crate::instance_delete::show(&ctx, self);
        crate::instance_backup::show(&ctx, self);
        crate::health_ui::show(&ctx, self);
        crate::preflight_ui::show(&ctx, self);
        crate::task_ui::show(&ctx, self);
        crate::manual_ui::show(&ctx, self);
        crate::pack_update_ui::show(&ctx, self);
        crate::optifine_ui::show(&ctx, self);
        crate::mod_tools_ui::show(&ctx, self);
        crate::log_ui::show(&ctx, self);
        crate::error_ui::show(&ctx, self);
        crate::pack_import_ui::show(&ctx, self);
        #[cfg(debug_assertions)]
        if self.screenshot_pending
            && (self.page != Page::Downloads
                || !self.service.versions.is_empty()
                || self.service.error.is_some()
                || !self.service.notice.is_empty())
        {
            self.screenshot_pending = false;
            ctx.request_screenshot(move |image| save_screenshot(&image));
        }
        self.render_shell(ui, &ctx);
        self.render_toast(&ctx);
        crate::renderer::record_first_frame(&ctx);
    }
}
impl NsclApp {
    pub(crate) fn render_shell(&mut self, ui: &mut Ui, ctx: &Context) {
        let compact = ctx.content_rect().width() < 1100.0;
        let horizontal_margin = if ctx.content_rect().width() < 760.0 {
            16
        } else if compact {
            24
        } else {
            36
        };
        self.top_bar(ui, ctx);
        egui::Panel::bottom("footer")
            .exact_size(32.0)
            .show_separator_line(false)
            .frame(
                egui::Frame::default()
                    .fill(theme::window_bg())
                    .stroke(egui::Stroke::new(1.0, theme::card_border())),
            )
            .show(ui, |ui| {
                ui.allocate_ui_with_layout(
                    ui.available_size(),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        ui.add_space(28.0);
                        ui.label(RichText::new("●").size(6.0).color(theme::accent()));
                        let activity = if self.service.busy() {
                            self.service.progress.stage.as_str()
                        } else if self.service.game.is_some() {
                            "游戏正在运行"
                        } else if self.updates.available() {
                            "有可用更新"
                        } else {
                            "就绪"
                        };
                        let status = if self.multiplayer_hidden() {
                            activity.to_owned()
                        } else {
                            format!("{activity}  ·  {}", self.multiplayer.status())
                        };
                        ui.add(
                            egui::Label::new(
                                RichText::new(status).size(11.0).color(theme::footer_text()),
                            )
                            .truncate(),
                        );
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            ui.add_space(20.0);
                            ui.label(RichText::new("NSCL").size(10.0).color(theme::footer_text()));
                            let (rect, _) =
                                ui.allocate_exact_size(Vec2::new(16.0, 12.0), egui::Sense::hover());
                            theme::star4(ui.painter(), rect.center(), 5.0, theme::footer_text());
                            ui.label(
                                RichText::new("JAVA EDITION")
                                    .size(10.0)
                                    .color(theme::footer_text()),
                            );
                        });
                    },
                );
            });

        egui::CentralPanel::default()
            .frame(
                egui::Frame::default()
                    .fill(theme::window_bg())
                    .inner_margin(egui::Margin {
                        left: horizontal_margin,
                        right: horizontal_margin,
                        top: if compact { 20 } else { 28 },
                        bottom: if compact { 16 } else { 24 },
                    }),
            )
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing.y = 0.0;
                if self.page == Page::Downloads {
                    egui::ScrollArea::vertical()
                        .id_salt("downloads-viewport")
                        .auto_shrink([false, false])
                        .show(ui, |ui| pages::downloads(ui, self));
                    return;
                }
                if self.page == Page::Settings {
                    pages::settings(ui, self);
                    return;
                }
                if self.page == Page::Instances {
                    egui::ScrollArea::vertical()
                        .id_salt("instances-viewport")
                        .auto_shrink([false, false])
                        .show(ui, |ui| crate::instance_ui::show(ui, self));
                    return;
                }
                egui::ScrollArea::vertical()
                    .id_salt(("page-content", self.page.title()))
                    .auto_shrink([false, false])
                    .show(ui, |ui| match self.page {
                        Page::Home => pages::home(ui, self),
                        Page::Instances => unreachable!(),
                        Page::Account => pages::account(ui, self),
                        Page::Downloads => unreachable!(),
                        Page::Multiplayer => crate::multiplayer_ui::show(ui, self),
                        Page::Settings => pages::settings(ui, self),
                        Page::About => pages::about(ui, self),
                    });
            });
    }
}

impl NsclApp {
    pub(crate) fn handle_resource_drop(&mut self, ctx: &egui::Context) {
        if self.page != Page::Instances {
            return;
        }
        let kind = match self.instance_browser.tab {
            crate::instance_ui::DetailTab::Mods => crate::content::LocalKind::Mods,
            crate::instance_ui::DetailTab::ResourcePacks => {
                crate::content::LocalKind::ResourcePacks
            }
            crate::instance_ui::DetailTab::Shaders => crate::content::LocalKind::Shaders,
            _ => return,
        };
        let paths: Vec<_> = ctx.input(|i| {
            i.raw
                .dropped_files
                .iter()
                .map(|f| f.path().to_path_buf())
                .collect()
        });
        if paths.is_empty() {
            return;
        }
        ctx.input_mut(|i| i.raw.dropped_files.clear());
        if self.instance_browser.filter == crate::instance_ui::Filter::Archived {
            self.service.error = Some("先恢复这个实例再导入。".into());
            return;
        }
        if self.service.busy() || self.service.game.is_some() {
            self.service.error = Some("请结束当前任务并退出游戏后导入。".into());
            return;
        }
        let Some(instance) = self
            .service
            .instances
            .iter()
            .find(|i| i.id == self.instance_browser.selected)
            .cloned()
        else {
            return;
        };
        if kind == crate::content::LocalKind::Mods
            && !self
                .service
                .installed
                .iter()
                .any(|v| v.id == instance.version_id && v.loader.is_some())
        {
            self.service.error = Some("此实例未安装模组加载器。".into());
            return;
        }
        self.service.content.adding = false;
        self.service.content.project = None;
        self.service.content.plan = None;
        self.service
            .local_import(&instance, kind, Some(paths), &self.settings, ctx);
    }

    pub(crate) fn handle_pack_drop(&mut self, ctx: &egui::Context) {
        if !matches!(self.page, Page::Home | Page::Downloads) {
            return;
        }
        let files: Vec<_> = ctx.input(|i| {
            i.raw
                .dropped_files
                .iter()
                .map(|f| f.path().to_path_buf())
                .filter(|p| {
                    p.extension().is_some_and(|e| {
                        e.eq_ignore_ascii_case("mrpack") || e.eq_ignore_ascii_case("zip")
                    })
                })
                .collect()
        });
        if files.is_empty() {
            return;
        }
        // A drop belongs to one task, even if egui requests another layout pass.
        ctx.input_mut(|i| i.raw.dropped_files.clear());
        if files.len() != 1 {
            self.service.error = Some("每次只能导入一个整合包。".into());
            return;
        }
        if self.service.busy() || self.service.game.is_some() {
            self.service.error = Some("请结束当前任务并退出游戏后导入整合包。".into());
            return;
        }
        if self.page == Page::Downloads {
            self.category = 1;
        }
        self.service
            .content_drop_install(&files[0], &self.settings, ctx);
    }

    pub fn remember_instance(&mut self) {
        self.settings.selected_instance = self.service.selected.clone();
        let (mut saved, _) = crate::store::load();
        saved.selected_instance = self.service.selected.clone();
        if let Err(error) = crate::store::save(&saved) {
            self.service.error = Some(error);
        }
    }
    pub fn open_log(&mut self) {
        self.log_export_status.clear();
        let Some(path) = &self.service.last_log else {
            return;
        };
        self.log_view = Some(crate::log_ui::Viewer::new(path.clone()));
    }

    fn top_bar(&mut self, ui: &mut Ui, ctx: &Context) {
        let stacked = ctx.content_rect().width() < 1100.0;
        egui::Panel::top("topbar")
            .exact_size(if stacked { 126.0 } else { 80.0 })
            .show_separator_line(false)
            .frame(
                egui::Frame::default()
                    .fill(theme::topbar_bg())
                    .stroke(egui::Stroke::new(1.0, theme::card_border())),
            )
            .show(ui, |ui| {
                let rect = ui.available_rect_before_wrap();
                let header_bottom = if stacked {
                    rect.top() + 60.0
                } else {
                    rect.bottom()
                };
                let center = if stacked {
                    egui::pos2(rect.center().x, rect.bottom() - 33.0)
                } else {
                    rect.center()
                };
                let drag = ui.interact(
                    rect,
                    ui.scope_id().with(egui::IdSalt::new("topbar-drag")),
                    Sense::DRAG,
                );
                if drag.dragged() {
                    ctx.send_viewport_cmd(ViewportCommand::StartDrag);
                }

                let use_short_name = rect.width() < 1480.0;
                let brand_width = if use_short_name { 180.0 } else { 340.0 };
                // 服主配了名字就用它，没有再显示启动器自己的品牌。
                let profile = self.server.as_ref().map(|loaded| &loaded.profile);
                let brand_title = match profile.filter(|p| !p.name.trim().is_empty()) {
                    Some(profile) => profile.name.trim().to_owned(),
                    None if use_short_name => "NSCL".to_owned(),
                    None => "NorthStar Minecraft Launcher".to_owned(),
                };
                let brand_sub = match profile.map(|p| p.tagline.trim()) {
                    Some(tagline) if !tagline.is_empty() => tagline.to_owned(),
                    _ => format!("v{}", env!("CARGO_PKG_VERSION")),
                };
                let brand_short = use_short_name && profile.is_none();
                let mut brand = ui.new_child(
                    UiBuilder::new()
                        .max_rect(egui::Rect::from_two_pos(
                            egui::pos2(rect.left() + 20.0, rect.top()),
                            egui::pos2(rect.left() + 20.0 + brand_width, header_bottom),
                        ))
                        .layout(egui::Layout::left_to_right(egui::Align::Center)),
                );
                brand.allocate_ui_with_layout(
                    brand.available_size(),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        ui.spacing_mut().item_spacing.x = 12.0;
                        let (star_rect, _) =
                            ui.allocate_exact_size(Vec2::new(36.0, 36.0), egui::Sense::hover());
                        ui.painter()
                            .rect_filled(star_rect, 11.0, theme::nav_active_bg());
                        theme::star4(ui.painter(), star_rect.center(), 12.0, theme::accent());
                        ui.allocate_ui_with_layout(
                            Vec2::new(brand_width - 48.0, 40.0),
                            egui::Layout::top_down(egui::Align::Min),
                            |ui| {
                                ui.spacing_mut().item_spacing.y = 3.0;
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(&brand_title)
                                            .size(if brand_short { 16.0 } else { 13.0 })
                                            .color(theme::body_text())
                                            .family(theme::bold_family()),
                                    )
                                    .truncate(),
                                );
                                ui.add(
                                    egui::Label::new(
                                        RichText::new(&brand_sub).size(11.0).color(theme::muted()),
                                    )
                                    .truncate(),
                                );
                            },
                        );
                    },
                );

                let navigation = Page::navigation(self.multiplayer_hidden());
                let nav_width = (97.0 * navigation.len() as f32 + 41.0).min(rect.width() - 32.0);
                let navigation_rect =
                    egui::Rect::from_center_size(center, Vec2::new(nav_width, 50.0));
                ui.painter().hline(
                    navigation_rect.x_range(),
                    navigation_rect.bottom(),
                    egui::Stroke::new(1.0, theme::card_border()),
                );
                let mut nav = ui.new_child(
                    UiBuilder::new()
                        .max_rect(egui::Rect::from_center_size(
                            center,
                            Vec2::new(nav_width - 16.0, 50.0),
                        ))
                        .layout(egui::Layout::left_to_right(egui::Align::Center)),
                );
                nav.horizontal_centered(|ui| {
                    ui.spacing_mut().item_spacing = Vec2::new(5.0, 0.0);
                    for item in &navigation {
                        let item = *item;
                        let active = self.page == item
                            || (self.page == Page::Instances && item == Page::Home);
                        let width = (nav_width - 41.0) / navigation.len() as f32;
                        if navigation_button(ui, item, active, width).clicked() {
                            self.page = item;
                        }
                    }
                });

                let mut controls = ui.new_child(
                    UiBuilder::new()
                        .max_rect(egui::Rect::from_two_pos(
                            egui::pos2(rect.right() - 140.0, rect.top()),
                            egui::pos2(rect.right() - 16.0, header_bottom),
                        ))
                        .layout(egui::Layout::right_to_left(egui::Align::Center)),
                );
                controls.allocate_ui_with_layout(
                    controls.available_size(),
                    egui::Layout::right_to_left(egui::Align::Center),
                    |ui| {
                        ui.spacing_mut().item_spacing.x = 8.0;
                        window_button(ui, "✕", egui::Color32::from_rgb(0xb7, 0x39, 0x49), || {
                            ctx.send_viewport_cmd(ViewportCommand::Close)
                        });
                        let maximized = ctx.input(|i| i.viewport().maximized.unwrap_or(false));
                        window_button(ui, "▢", theme::hover(), || {
                            ctx.send_viewport_cmd(ViewportCommand::Maximized(!maximized))
                        });
                        window_button(ui, "—", theme::hover(), || {
                            ctx.send_viewport_cmd(ViewportCommand::Minimized(true))
                        });
                    },
                );
            });
    }
}

fn navigation_button(ui: &mut Ui, page: Page, selected: bool, width: f32) -> egui::Response {
    let (rect, response) = ui.allocate_exact_size(Vec2::new(width, 38.0), Sense::click());
    response.widget_info(|| egui::WidgetInfo::labeled(egui::Role::Button, true, page.title()));
    let fill = if selected {
        theme::nav_active_bg()
    } else if response.hovered() {
        theme::secondary_bg()
    } else {
        Color32::TRANSPARENT
    };
    let color = if selected {
        theme::nav_active()
    } else {
        theme::nav_text()
    };
    ui.painter().rect_filled(rect, 6.0, fill);
    if selected {
        ui.painter().hline(
            (rect.left() + 14.0)..=(rect.right() - 14.0),
            rect.bottom() + 6.0,
            egui::Stroke::new(2.0, theme::accent()),
        );
    }
    if width >= 70.0 {
        theme::icon(
            ui.painter(),
            egui::Rect::from_min_size(rect.min + Vec2::new(14.0, 11.0), Vec2::splat(16.0)),
            page.icon(),
            color,
        );
    }
    ui.painter().text(
        if width >= 70.0 {
            rect.min + Vec2::new(40.0, 19.0)
        } else {
            rect.center()
        },
        if width >= 70.0 {
            egui::Align2::LEFT_CENTER
        } else {
            egui::Align2::CENTER_CENTER
        },
        page.title(),
        egui::FontId::proportional(14.0),
        color,
    );
    if response.has_focus() {
        ui.painter().rect_stroke(
            rect,
            10.0,
            egui::Stroke::new(1.5, theme::accent()),
            egui::StrokeKind::Inside,
        );
    }
    response.on_hover_cursor(egui::CursorIcon::PointingHand)
}

fn window_button(ui: &mut Ui, label: &str, hover: Color32, action: impl FnOnce()) {
    let response = styled_button(
        ui,
        RichText::new(label).size(14.0).color(theme::body_text()),
        &ButtonStyle {
            hover,
            active: hover,
            radius: 5.0,
            min_size: Vec2::new(36.0, 32.0),
            padding: Vec2::new(8.0, 6.0),
            ..Default::default()
        },
    );
    let accessible_name = match label {
        "✕" => "关闭启动器",
        "▢" => "最大化或还原窗口",
        _ => "最小化窗口",
    };
    response.widget_info(|| egui::WidgetInfo::labeled(egui::Role::Button, true, accessible_name));
    if response.clicked() {
        action();
    }
}

pub struct ButtonStyle {
    pub fill: Color32,
    pub hover: Color32,
    pub active: Color32,
    pub radius: f32,
    pub min_size: Vec2,
    pub padding: Vec2,
    pub stroke: Option<egui::Stroke>,
}

impl Default for ButtonStyle {
    fn default() -> Self {
        Self {
            fill: Color32::TRANSPARENT,
            hover: theme::hover(),
            active: theme::hover(),
            radius: 6.0,
            min_size: Vec2::ZERO,
            padding: Vec2::new(16.0, 10.0),
            stroke: None,
        }
    }
}

pub fn styled_button(ui: &mut Ui, text: RichText, style: &ButtonStyle) -> egui::Response {
    let label = text.text().to_owned();
    let galley = egui::WidgetText::from(text).into_galley(
        ui,
        Some(egui::TextWrapMode::Extend),
        f32::INFINITY,
        egui::TextStyle::Button,
    );
    let size = (galley.size() + style.padding * 2.0).max(style.min_size);
    let (rect, response) = ui.allocate_exact_size(size, Sense::click());
    response.widget_info(|| egui::WidgetInfo::labeled(egui::Role::Button, ui.is_enabled(), &label));
    let hover = ui
        .ctx()
        .animate_bool(response.id.with("button-hover"), response.hovered());
    let fill = if response.is_pointer_button_down_on() {
        style.active
    } else {
        let from = style.fill.to_array();
        let to = style.hover.to_array();
        let color: [u8; 4] =
            std::array::from_fn(|i| egui::lerp(from[i] as f32..=to[i] as f32, hover) as u8);
        Color32::from_rgba_premultiplied(color[0], color[1], color[2], color[3])
    };
    let mut painter = ui.painter().clone();
    if !ui.is_enabled() {
        painter.multiply_opacity(0.5);
    }
    painter.rect_filled(rect, CornerRadius::same(style.radius as u8), fill);
    if let Some(stroke) = style.stroke {
        painter.rect_stroke(rect, style.radius, stroke, egui::StrokeKind::Inside);
    }
    if response.has_focus() {
        painter.rect_stroke(
            rect.expand(3.0),
            style.radius,
            egui::Stroke::new(2.0, theme::accent()),
            egui::StrokeKind::Outside,
        );
    }
    painter.galley(
        rect.center() - galley.size() * 0.5,
        galley,
        theme::body_text(),
    );
    if ui.is_enabled() {
        response.on_hover_cursor(egui::CursorIcon::PointingHand)
    } else {
        response.on_hover_cursor(egui::CursorIcon::NotAllowed)
    }
}

pub fn badge_muted(ui: &mut Ui, text: &str) {
    badge_widget(ui, text, true);
}

fn badge_widget(ui: &mut Ui, text: &str, muted: bool) {
    let galley = ui.painter().layout_no_wrap(
        text.to_owned(),
        egui::FontId::proportional(11.0),
        theme::body_text(),
    );
    let (rect, _) = ui.allocate_exact_size(Vec2::new(galley.size().x + 22.0, 26.0), Sense::hover());
    paint_badge(ui.painter(), rect, text, muted);
}

fn paint_badge(painter: &egui::Painter, rect: egui::Rect, text: &str, muted: bool) {
    painter.rect_filled(
        rect,
        8.0,
        if muted {
            theme::secondary_bg()
        } else {
            theme::nav_active_bg()
        },
    );
    painter.rect_stroke(
        rect,
        8.0,
        egui::Stroke::new(
            1.0,
            if muted {
                Color32::TRANSPARENT
            } else {
                theme::badge_border()
            },
        ),
        egui::StrokeKind::Inside,
    );
    painter.text(
        rect.center(),
        egui::Align2::CENTER_CENTER,
        text,
        egui::FontId::proportional(11.0),
        if muted {
            theme::muted()
        } else {
            theme::badge_text()
        },
    );
}

pub fn primary_button(ui: &mut Ui, label: &str) -> bool {
    styled_button(
        ui,
        RichText::new(label)
            .size(14.0)
            .family(theme::bold_family())
            .color(theme::on_accent()),
        &ButtonStyle {
            fill: theme::accent(),
            hover: theme::accent_hover(),
            active: theme::accent_hover(),
            min_size: Vec2::new(
                if label == "保存设置" {
                    100.0
                } else {
                    160.0
                },
                42.0,
            ),
            ..Default::default()
        },
    )
    .clicked()
}

pub fn tab_button(ui: &mut Ui, label: &str, selected: bool) -> bool {
    styled_button(
        ui,
        RichText::new(label).size(14.0).color(if selected {
            theme::accent()
        } else {
            theme::muted()
        }),
        &ButtonStyle {
            fill: if selected {
                theme::nav_active_bg()
            } else {
                Color32::TRANSPARENT
            },
            hover: theme::hover(),
            active: theme::hover(),
            // 页签会越来越多，宽度按文字撑开、下限给窄一点；文字长的自己会被撑宽。
            min_size: Vec2::new(72.0, theme::CONTROL_HEIGHT),
            stroke: selected.then_some(egui::Stroke::new(1.0, theme::badge_border())),
            ..Default::default()
        },
    )
    .clicked()
}

pub fn heading(ui: &mut Ui, text: &str) {
    ui.label(
        RichText::new(text)
            .size(20.0)
            .family(theme::bold_family())
            .color(theme::heading()),
    );
}

pub fn body(ui: &mut Ui, text: &str) {
    ui.label(RichText::new(text).size(14.0).color(theme::muted()));
}

pub fn hint(ui: &mut Ui, text: &str) {
    ui.label(RichText::new(text).size(12.0).color(theme::hint()));
}

fn initial_page() -> Page {
    #[cfg(debug_assertions)]
    if let Ok(title) = std::env::var("NSCL_PREVIEW_PAGE") {
        return Page::ALL
            .into_iter()
            .chain([Page::Instances])
            .find(|page| page.title() == title)
            .unwrap_or(Page::Home);
    }
    Page::Home
}

// 显式启用的开发截图，用于与 image/ 中的参照图核对；发布构建不包含此功能。
#[cfg(debug_assertions)]
fn save_screenshot(image: &egui::ColorImage) {
    use std::io::Write;
    let (width, height) = (image.size[0] as u32, image.size[1] as u32);
    let row = (width * 3) as usize;
    let padding = (4 - row % 4) % 4;
    let data_size = (row + padding) * height as usize;
    let mut header = Vec::with_capacity(54);
    header.extend_from_slice(b"BM");
    header.extend_from_slice(&((54 + data_size) as u32).to_le_bytes());
    header.extend_from_slice(&[0; 4]);
    header.extend_from_slice(&54u32.to_le_bytes());
    header.extend_from_slice(&40u32.to_le_bytes());
    header.extend_from_slice(&(width as i32).to_le_bytes());
    header.extend_from_slice(&(height as i32).to_le_bytes());
    header.extend_from_slice(&1u16.to_le_bytes());
    header.extend_from_slice(&24u16.to_le_bytes());
    header.extend_from_slice(&[0; 4]);
    header.extend_from_slice(&(data_size as u32).to_le_bytes());
    header.extend_from_slice(&[0; 16]);
    let mut body = Vec::with_capacity(data_size);
    for y in (0..height).rev() {
        for x in 0..width {
            let pixel = image.pixels[y as usize * width as usize + x as usize];
            body.extend_from_slice(&[pixel.b(), pixel.g(), pixel.r()]);
        }
        body.extend(std::iter::repeat_n(0u8, padding));
    }
    let path = std::env::var("NSCL_SCREENSHOT")
        .ok()
        .filter(|path| path != "1")
        .unwrap_or_else(|| "target/debug/nscl-shot.bmp".to_owned());
    let Ok(mut file) = std::fs::File::create(path) else {
        return;
    };
    let _ = file.write_all(&header);
    let _ = file.write_all(&body);
}

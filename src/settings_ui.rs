use crate::{
    app::{self, NsclApp},
    pages::{download_button, input_focus, input_frame, task_status},
    theme,
};
use egui::{FontId, RichText, Ui, Vec2};

pub fn show(ui: &mut Ui, app: &mut NsclApp) {
    if app.service.busy() {
        theme::card(24).show(ui, |ui| {
            app::hint(ui, "后台任务进行中，完成或取消后可修改设置。");
            task_status(ui, app);
        });
        return;
    }
    ui.horizontal(|ui| {
        let width = (ui.available_width() - 124.0).max(0.0);
        ui.allocate_ui_with_layout(
            Vec2::new(width, 44.0),
            egui::Layout::left_to_right(egui::Align::Center),
            |ui| {
                ui.set_min_width(width);
                ui.add(
                    egui::Label::new(
                        RichText::new("修改后保存，应用到下一次启动。")
                            .size(13.0)
                            .color(theme::muted()),
                    )
                    .truncate(),
                );
            },
        );
        if app::primary_button(ui, "保存设置") {
            save(app);
        }
    });
    if !app.save_status.is_empty() {
        ui.add_space(8.0);
        app::body(ui, &app.save_status);
    }
    ui.add_space(18.0);
    egui::ScrollArea::vertical()
        .id_salt("launcher-settings")
        .auto_shrink([false, false])
        .show(ui, |ui| {
            ui.spacing_mut().item_spacing = Vec2::new(24.0, 0.0);
            if ui.available_width() >= 1160.0 {
                ui.columns(2, |columns| {
                    java(&mut columns[0], app);
                    columns[0].add_space(20.0);
                    directories(&mut columns[0], app);
                    columns[0].add_space(20.0);
                    banner(&mut columns[0], app);
                    memory(&mut columns[1], app);
                    columns[1].add_space(20.0);
                    network(&mut columns[1], app);
                });
            } else {
                java(ui, app);
                ui.add_space(20.0);
                memory(ui, app);
                ui.add_space(20.0);
                directories(ui, app);
                ui.add_space(20.0);
                network(ui, app);
                ui.add_space(20.0);
                banner(ui, app);
            }
            ui.add_space(20.0);
            egui::CollapsingHeader::new("全局高级启动设置").show(ui, |ui| {
                crate::launch_options_ui::show(ui, &mut app.settings.launch)
            });
            egui::CollapsingHeader::new("外观与辅助功能").show(ui, |ui| {
                ui.horizontal_wrapped(|ui| {
                    for (value,label) in [(crate::store::ThemeChoice::Dark,"深色"),(crate::store::ThemeChoice::Light,"浅色"),(crate::store::ThemeChoice::HighContrast,"高对比度")] {
                        ui.selectable_value(&mut app.settings.appearance.theme,value,label);
                    }
                });
                ui.add(egui::Slider::new(&mut app.settings.appearance.scale,0.75..=1.75).text("界面与字体缩放"));
                ui.checkbox(&mut app.settings.appearance.reduced_motion,"减少界面动画");
                ui.label("Tab / Shift+Tab 在控件间移动，Enter / 空格激活；F1 查看快捷键，Ctrl+0 恢复 100% 缩放。");
            });
        });
}

fn section(ui: &mut Ui, title: &str, symbol: theme::Icon, content: impl FnOnce(&mut Ui, f32)) {
    let width = (ui.available_width() - 50.0).max(0.0);
    theme::card(24).show(ui, |ui| {
        ui.set_width(width);
        ui.spacing_mut().item_spacing.y = 0.0;
        theme::section_heading(ui, title, symbol);
        content(ui, width);
    });
}

fn java(ui: &mut Ui, app: &mut NsclApp) {
    section(ui, "Java 运行环境", theme::Icon::Java, |ui, width| {
        ui.checkbox(&mut app.settings.auto_java, "按游戏版本自动选择 Java");
        ui.add_space(10.0);
        ui.label("Java 可执行文件路径");
        ui.add_space(10.0);
        ui.horizontal(|ui| {
            let edit = egui::TextEdit::singleline(&mut app.settings.java_path)
                .font(FontId::proportional(14.0))
                .hint_text("选择或填写 java.exe / javaw.exe")
                .frame(input_frame())
                .margin(Vec2::new(14.0, 12.0))
                .desired_width((width - 94.0).max(80.0));
            let response = ui.add(edit);
            input_focus(ui, &response);
            if response.changed() {
                app.settings.auto_java = false;
                app.save_status.clear();
            }
            if ui
                .add_enabled(
                    !app.service.java_busy,
                    egui::Button::new("浏览…").min_size(Vec2::new(84.0, 0.0)),
                )
                .on_hover_text("选择 java.exe 或 javaw.exe，并立即检测版本")
                .clicked()
            {
                match crate::file_picker::java() {
                    Ok(Some(path)) => {
                        app.settings.java_path = path.to_string_lossy().into_owned();
                        app.settings.auto_java = false;
                        app.save_status.clear();
                        app.service
                            .inspect_java(Some(app.settings.java_path.clone()), ui.ctx());
                    }
                    Ok(None) => {}
                    Err(e) => app.save_status = e,
                }
            }
        });
        ui.add_space(10.0);
        app::hint(
            ui,
            "默认按实例要求自动选择已安装的 Java 主版本和架构；点击「浏览…」或直接输入路径即可自己添加任意 Java。",
        );
        ui.add_space(12.0);
        theme::toolbar(ui, |ui| {
            if download_button(ui, "扫描 Java", !app.service.java_busy) {
                app.service.inspect_java(None, ui.ctx());
            }
            if !app.settings.auto_java
                && download_button(
                    ui,
                    "检测当前路径",
                    !app.service.java_busy && !app.settings.java_path.trim().is_empty(),
                )
            {
                app.service
                    .inspect_java(Some(app.settings.java_path.clone()), ui.ctx());
            }
            if !app.settings.auto_java && ui.button("恢复自动匹配").clicked() {
                app.settings.auto_java = true;
                app.settings.java_path.clear();
            }
        });
        if !app.service.java_runtimes.is_empty() {
            ui.add_space(12.0);
            egui::ComboBox::from_id_salt("detected-java")
                .width(width)
                .selected_text("从检测到的 Java 中选择……")
                .show_ui(ui, |ui| {
                    for runtime in &app.service.java_runtimes {
                        if ui
                            .selectable_label(
                                false,
                                format!("{}\n{}", runtime.label(), runtime.path.display()),
                            )
                            .clicked()
                        {
                            app.settings.java_path = runtime.path.to_string_lossy().into_owned();
                            app.settings.auto_java = false;
                        }
                    }
                });
        }
        ui.add_space(14.0);
        theme::toolbar(ui, |ui| {
            ui.label("安装");
            egui::ComboBox::from_id_salt("install-java-major")
                .width(88.0)
                .selected_text(format!("Java {}", app.service.java_install_major))
                .show_ui(ui, |ui| {
                    for major in [8, 11, 17, 21, 25] {
                        ui.selectable_value(
                            &mut app.service.java_install_major,
                            major,
                            format!("Java {major}"),
                        );
                    }
                });
            if ui
                .add_enabled(!app.service.java_busy, egui::Button::new("下载并安装"))
                .clicked()
            {
                app.service.install_java(&app.settings, ui.ctx());
            }
            let required = app
                .service
                .instances
                .iter()
                .find(|i| i.id == app.service.selected)
                .and_then(|i| app.service.installed.iter().find(|v| v.id == i.version_id))
                .map(|v| v.java_major);
            if ui
                .add_enabled(required.is_some(), egui::Button::new("按当前实例选择"))
                .clicked()
                && let Some(major) = required
            {
                app.service.java_install_major = major;
            }
        });
        ui.add_space(10.0);
        app::hint(
            ui,
            "下载 Eclipse Temurin JRE，校验后安装到启动器数据目录，启用自动选择后即可匹配。支持 Windows。",
        );
        if !app.service.java_status.is_empty() {
            ui.add_space(10.0);
            app::body(ui, &app.service.java_status);
        }
    });
}

fn memory(ui: &mut Ui, app: &mut NsclApp) {
    section(ui, "游戏内存", theme::Icon::Memory, |ui, width| {
        ui.checkbox(&mut app.settings.auto_memory, "自动分配游戏内存");
        ui.add_space(10.0);
        if !app.settings.auto_memory {
            ui.label("内存上限（MiB）");
            ui.add_space(10.0);
            let response = ui.add(
                egui::TextEdit::singleline(&mut app.memory_input)
                    .font(FontId::proportional(14.0))
                    .frame(input_frame())
                    .margin(Vec2::new(14.0, 12.0))
                    .desired_width(width),
            );
            input_focus(ui, &response);
            if response.changed() {
                app.save_status.clear();
            }
            ui.add_space(10.0);
        }
        if app.settings.auto_memory {
            let version = app
                .service
                .instances
                .iter()
                .find(|i| i.id == app.service.selected)
                .and_then(|i| app.service.installed.iter().find(|v| v.id == i.version_id));
            let (major, modded) = version
                .map(|v| (v.java_major, v.loader.is_some()))
                .unwrap_or((17, false));
            match nscl::memory::automatic(major, modded) {
                Ok(memory) => {
                    ui.label(
                        RichText::new(format!("{memory} MiB"))
                            .size(26.0)
                            .family(theme::bold_family())
                            .color(theme::accent()),
                    );
                    ui.add_space(10.0);
                    app::hint(ui, "启动时按可用物理内存重新计算，并为系统保留空间。");
                }
                Err(error) => app::hint(ui, &error),
            }
        } else {
            app::hint(ui, "范围 1024–32768 MiB；实例的单独配置优先于此处设置。");
        }
    });
}

fn directories(ui: &mut Ui, app: &mut NsclApp) {
    section(ui, "游戏目录", theme::Icon::Folder, |ui, width| {
        ui.label("Minecraft 游戏目录");
        ui.add_space(10.0);
        egui::ComboBox::from_id_salt("game-directories")
            .width(width)
            .wrap_mode(egui::TextWrapMode::Truncate)
            .selected_text(if app.settings.game_directory.trim().is_empty() {
                "默认：启动器所在目录"
            } else {
                &app.settings.game_directory
            })
            .show_ui(ui, |ui| {
                ui.selectable_value(
                    &mut app.settings.game_directory,
                    String::new(),
                    "默认：启动器所在目录",
                );
                for path in app.settings.game_directories.clone() {
                    ui.selectable_value(&mut app.settings.game_directory, path.clone(), &path);
                }
            });
        ui.add_space(10.0);
        theme::toolbar(ui, |ui| {
            ui.add(
                egui::TextEdit::singleline(&mut app.new_game_directory)
                    .hint_text("添加 MC 路径，例如 D:\\Minecraft 或已有 .minecraft 目录")
                    .desired_width((width - 124.0).max(180.0)),
            );
            if ui.button("添加路径").clicked() {
                match crate::store::add_game_directory(&mut app.settings, &app.new_game_directory) {
                    Ok(()) => {
                        app.new_game_directory.clear();
                        app.save_status = "目录已添加并选中，保存设置后应用。".into();
                    }
                    Err(error) => app.save_status = error,
                }
            }
        });
        ui.add_space(10.0);
        app::hint(
            ui,
            "默认使用启动器所在目录；目录中已有 .minecraft 文件夹时优先使用它。可直接添加 .minecraft 路径，切换不会移动或删除已有文件。",
        );
        app::hint(
            ui,
            "保存后扫描 versions 目录，自动识别其他启动器安装的已有版本。",
        );
        app::hint(
            ui,
            &format!(
                "当前目录：{}",
                crate::store::game_directory(&app.settings).display()
            ),
        );
        ui.add_space(20.0);
        ui.label("新实例默认隔离模式");
        ui.add_space(10.0);
        egui::ComboBox::from_id_salt("default-isolation")
            .selected_text(app.settings.default_isolation.label())
            .show_ui(ui, |ui| {
                for mode in crate::instances::Isolation::ALL {
                    ui.selectable_value(&mut app.settings.default_isolation, mode, mode.label());
                }
            });
        ui.add_space(10.0);
        app::hint(
            ui,
            "仅用于新安装版本与新建实例。隔离模式分别保存存档、模组、配置和截图；共享模式共用当前游戏根目录。已有实例可在「管理实例 → 配置」修改，整合包始终隔离。",
        );
    });
}

fn network(ui: &mut Ui, app: &mut NsclApp) {
    section(ui, "下载与网络", theme::Icon::Download, |ui, width| {
        ui.label("下载源");
        ui.add_space(10.0);
        egui::ComboBox::from_id_salt("download-source")
            .width(width)
            .selected_text(app.settings.source.kind.label())
            .show_ui(ui, |ui| {
                for kind in crate::minecraft::SourceKind::ALL {
                    ui.selectable_value(&mut app.settings.source.kind, kind, kind.label());
                }
            });
        if app.settings.source.kind == crate::minecraft::SourceKind::Custom {
            ui.add_space(12.0);
            settings_input(
                ui,
                "自定义镜像根地址（BMCLAPI 兼容）",
                &mut app.settings.source.custom_base,
                width,
            );
            app::hint(
                ui,
                "例如 https://example.com；需支持 /mc/game、/v1、/maven、/assets，Fabric 还需 /fabric-meta。",
            );
        }
        ui.add_space(10.0);
        if app.settings.source.kind == crate::minecraft::SourceKind::Auto {
            app::hint(
                ui,
                "自动模式依次尝试 BMCLAPI（bangbang93）、minguncle 和官方源；连接失败或校验不通过时切换到下一来源。",
            );
        } else {
            ui.checkbox(
                &mut app.settings.source.fallback_to_official,
                "镜像失败或校验不通过时回退到官方源",
            );
        }
        ui.add_space(16.0);
        ui.label("下载连接方式");
        ui.add_space(10.0);
        egui::ComboBox::from_id_salt("download-proxy-mode")
            .width(width)
            .selected_text(app.settings.source.proxy_mode.label())
            .show_ui(ui, |ui| {
                for mode in crate::minecraft::ProxyMode::ALL {
                    ui.selectable_value(&mut app.settings.source.proxy_mode, mode, mode.label());
                }
            });
        ui.add_space(10.0);
        app::hint(
            ui,
            "直连仅影响游戏下载、加载器与 Modrinth 请求，不修改系统代理设置。",
        );
        ui.add_space(16.0);
        ui.checkbox(
            &mut app.settings.littleskin_skins,
            "离线账号从 LittleSkin 读取皮肤",
        );
        ui.add_space(10.0);
        app::hint(
            ui,
            "按玩家名向 littleskin.cn 查询已上传的皮肤，仅发送名字本身，不含任何账号凭据；关闭后离线账号显示本地预览或默认皮肤。",
        );
    });
}

fn save(app: &mut NsclApp) {
    if let Err(e) = app.settings.launch.validate() {
        app.save_status = e;
        return;
    }
    let memory = app
        .memory_input
        .trim()
        .parse::<u32>()
        .ok()
        .filter(|m| (1024..=32768).contains(m));
    if app.settings.auto_memory || memory.is_some() {
        if let Err(error) = app.settings.source.base() {
            app.save_status = error;
            return;
        }
        if let Err(error) =
            crate::accounts::validate_client_id(app.settings.microsoft_client_id.trim())
        {
            app.save_status = error;
            return;
        }
        if let Err(error) =
            crate::accounts::validate_redirect_uri(app.settings.microsoft_redirect_uri.trim())
        {
            app.save_status = error;
            return;
        }
        if let Some(memory) = memory {
            app.settings.memory = memory;
        }
        app.settings.java_path = app.settings.java_path.trim().to_owned();
        app.settings.microsoft_client_id = app.settings.microsoft_client_id.trim().to_owned();
        app.settings.microsoft_redirect_uri = app.settings.microsoft_redirect_uri.trim().to_owned();
        app.save_status = match crate::store::save(&app.settings) {
            Ok(()) => {
                app.service.refresh(&app.settings);
                app.service.invalidate_versions();
                app.service.notice.clear();
                "设置已保存，新任务将使用当前下载源和游戏目录。".to_owned()
            }
            Err(e) => e,
        };
    } else {
        app.save_status = "内存必须为 1024–32768 MiB 之间的整数。".to_owned();
    }
}

fn settings_input(ui: &mut Ui, label: &str, value: &mut String, width: f32) {
    ui.label(label);
    ui.add_space(10.0);
    let response = ui.add(
        egui::TextEdit::singleline(value)
            .font(FontId::proportional(14.0))
            .frame(input_frame())
            .desired_width(width),
    );
    input_focus(ui, &response);
    ui.add_space(10.0);
}

/// 首页横幅个性化：内置插画 / 自定义图片 / 纯色背景，外加全局主题色。
fn banner(ui: &mut Ui, app: &mut NsclApp) {
    use crate::store::BannerStyle;
    section(ui, "首页横幅", theme::Icon::Image, |ui, width| {
        ui.label("背景样式");
        ui.add_space(10.0);
        ui.horizontal_wrapped(|ui| {
            for (value, label) in [
                (BannerStyle::Builtin, "内置插画"),
                (BannerStyle::Image, "自定义图片"),
                (BannerStyle::Solid, "纯色背景"),
            ] {
                ui.selectable_value(&mut app.settings.appearance.banner.style, value, label);
            }
        });
        ui.add_space(12.0);
        match app.settings.appearance.banner.style {
            BannerStyle::Builtin => {
                app::hint(ui, "显示内置的山脊插画；想换色调可直接修改下方的主题色。");
            }
            BannerStyle::Image => {
                ui.horizontal(|ui| {
                    let edit =
                        egui::TextEdit::singleline(&mut app.settings.appearance.banner.image)
                            .font(FontId::proportional(13.0))
                            .hint_text("PNG / JPEG / WebP 图片路径")
                            .frame(input_frame())
                            .margin(Vec2::new(14.0, 10.0))
                            .desired_width((width - 200.0).max(120.0));
                    let response = ui.add(edit);
                    input_focus(ui, &response);
                    if ui.button("选择图片…").clicked() {
                        match crate::file_picker::image() {
                            Ok(Some(path)) => {
                                app.settings.appearance.banner.image =
                                    path.to_string_lossy().into_owned();
                            }
                            Ok(None) => {}
                            Err(error) => app.save_status = error,
                        }
                    }
                    if ui.button("清除").clicked() {
                        app.settings.appearance.banner.image.clear();
                    }
                });
                ui.add_space(10.0);
                app::hint(
                    ui,
                    "图片按 cover 方式铺满横幅（居中裁切），左侧自动加暗以保证标题可读。",
                );
            }
            BannerStyle::Solid => {
                ui.horizontal(|ui| {
                    ui.label("背景色");
                    ui.add_space(6.0);
                    ui.color_edit_button_srgb(&mut app.settings.appearance.banner.color);
                    ui.add_space(10.0);
                    for preset in [
                        [0x1d, 0x3a, 0x30],
                        [0x1b, 0x2b, 0x3f],
                        [0x33, 0x2b, 0x3f],
                        [0x3b, 0x2f, 0x24],
                        [0x24, 0x24, 0x27],
                    ] {
                        let color = egui::Color32::from_rgb(preset[0], preset[1], preset[2]);
                        if ui
                            .add(
                                egui::Button::new("")
                                    .fill(color)
                                    .min_size(Vec2::new(26.0, 26.0)),
                            )
                            .clicked()
                        {
                            app.settings.appearance.banner.color = preset;
                        }
                    }
                });
                ui.add_space(10.0);
                app::hint(ui, "纯色背景会叠加一点斜向渐变和同色系月亮，避免整块死板。");
            }
        }
        ui.add_space(14.0);
        ui.horizontal(|ui| {
            ui.checkbox(
                &mut app.settings.appearance.banner.use_accent,
                "自定义主题色",
            );
            ui.add_enabled_ui(app.settings.appearance.banner.use_accent, |ui| {
                ui.color_edit_button_srgb(&mut app.settings.appearance.banner.accent);
            });
        });
        ui.add_space(10.0);
        app::hint(
            ui,
            "主题色影响按钮、导航高亮和横幅的月色光晕；关闭后跟随深色 / 浅色 / 高对比度主题。",
        );
        let banner = app.settings.appearance.banner.clone();
        app.banner.sync(&banner, ui.ctx());
        if !app.banner.error().is_empty() {
            ui.add_space(8.0);
            ui.label(
                RichText::new(app.banner.error())
                    .size(12.0)
                    .color(egui::Color32::from_rgb(0xe3, 0x8b, 0x7b)),
            );
        }
    });
}

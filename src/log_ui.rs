use crate::{app::NsclApp, diagnostics::Report};
use std::{
    path::PathBuf,
    sync::mpsc::{self, Receiver},
    time::{Duration, Instant},
};

mod parse;
use crate::theme;
use parse::{Entry, Level};

struct Loaded {
    report: Report,
    entries: Vec<Vec<Entry>>,
}
impl Loaded {
    fn new(report: Report) -> Self {
        let entries = report
            .logs
            .iter()
            .map(|log| parse::parse(&log.text))
            .collect();
        Self { report, entries }
    }
}

struct Line {
    number: Option<usize>,
    text: String,
    prefix: usize,
    level: Level,
}

pub struct Viewer {
    path: PathBuf,
    loaded: Option<Loaded>,
    pending: Option<Receiver<Result<Loaded, String>>>,
    last_read: Instant,
    query: String,
    levels: [bool; 4],
    source: usize,
    live: bool,
    follow: bool,
    jump_to_end: bool,
    wrap: bool,
    raw: bool,
    error: String,
    dirty: bool,
    lines: Vec<Line>,
    counts: [usize; 4],
    matched: usize,
    total: usize,
    highlight: Option<regex::Regex>,
}
impl Viewer {
    fn blank(path: PathBuf) -> Self {
        Self {
            path,
            loaded: None,
            pending: None,
            last_read: Instant::now(),
            query: String::new(),
            levels: [true; 4],
            source: 0,
            live: true,
            follow: true,
            jump_to_end: false,
            wrap: true,
            raw: false,
            error: String::new(),
            dirty: true,
            lines: Vec::new(),
            counts: [0; 4],
            matched: 0,
            total: 0,
            highlight: None,
        }
    }
    pub fn new(path: PathBuf) -> Self {
        let mut viewer = Self::blank(path);
        viewer.refresh();
        viewer
    }
    fn refresh(&mut self) {
        if self.pending.is_some() {
            return;
        }
        let (tx, rx) = mpsc::channel();
        let path = self.path.clone();
        std::thread::spawn(move || {
            let _ = tx.send(
                Report::load(&path)
                    .map(Loaded::new)
                    .map_err(|e| e.to_string()),
            );
        });
        self.pending = Some(rx);
        self.last_read = Instant::now();
    }
    fn poll(&mut self) {
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(result) => {
                    self.pending = None;
                    match result {
                        Ok(loaded) => {
                            self.loaded = Some(loaded);
                            self.error.clear();
                            self.dirty = true;
                        }
                        Err(e) => self.error = e,
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.error = "日志读取失败，请刷新重试。".into();
                }
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        if self.live && self.last_read.elapsed() >= Duration::from_millis(500) {
            self.refresh();
        }
    }

    fn rebuild(&mut self) {
        if !self.dirty {
            return;
        }
        self.dirty = false;
        self.lines.clear();
        self.counts = [0; 4];
        self.matched = 0;
        self.total = 0;
        let query = self.query.to_lowercase();
        self.highlight = (!query.is_empty())
            .then(|| {
                regex::RegexBuilder::new(&regex::escape(&self.query))
                    .case_insensitive(true)
                    .build()
                    .ok()
            })
            .flatten();
        let Some(loaded) = &self.loaded else {
            return;
        };
        if loaded.report.logs.is_empty() {
            return;
        }
        self.source = self.source.min(loaded.report.logs.len() - 1);
        let entries = &loaded.entries[self.source];
        for entry in entries {
            self.counts[entry.level.index()] += 1;
        }
        if self.raw {
            for (number, text) in loaded.report.logs[self.source].text.lines().enumerate() {
                self.total += 1;
                if query.is_empty() || text.to_lowercase().contains(&query) {
                    self.matched += 1;
                    self.lines.push(Line {
                        number: Some(number + 1),
                        text: text.to_owned(),
                        prefix: 0,
                        level: Level::Info,
                    });
                }
            }
        } else {
            self.total = entries.len();
            for (number, entry) in entries.iter().enumerate() {
                if !entry.matches(&query, &self.levels) {
                    continue;
                }
                self.matched += 1;
                for (index, message) in entry.message.split('\n').enumerate() {
                    let prefix = if index == 0 {
                        entry.prefix.as_str()
                    } else {
                        ""
                    };
                    self.lines.push(Line {
                        number: (index == 0).then_some(number + 1),
                        text: format!("{prefix}{message}"),
                        prefix: prefix.len(),
                        level: entry.level,
                    });
                }
            }
        }
    }

    fn copy_text(&self) -> String {
        self.lines
            .iter()
            .map(|line| line.text.as_str())
            .collect::<Vec<_>>()
            .join("\n")
    }
}

fn level_color(level: Level) -> egui::Color32 {
    match level {
        Level::Error => theme::log_error(),
        Level::Warn => theme::log_warning(),
        Level::Info => theme::body_text(),
        Level::Debug => theme::muted(),
    }
}

fn line_job(line: &Line, highlight: Option<&regex::Regex>, width: f32) -> egui::text::LayoutJob {
    let mut job = egui::text::LayoutJob::default();
    job.wrap.max_width = width;
    let matches: Vec<_> = highlight
        .into_iter()
        .flat_map(|pattern| pattern.find_iter(&line.text))
        .collect();
    for (start, end, color) in [
        (0, line.prefix, theme::muted()),
        (line.prefix, line.text.len(), level_color(line.level)),
    ] {
        let mut cursor = start;
        for hit in &matches {
            let left = hit.start().max(start);
            let right = hit.end().min(end);
            if left >= right {
                continue;
            }
            append_text(&mut job, &line.text[cursor..left], color, false);
            append_text(&mut job, &line.text[left..right], color, true);
            cursor = right;
        }
        append_text(&mut job, &line.text[cursor..end], color, false);
    }
    job
}

fn append_text(job: &mut egui::text::LayoutJob, text: &str, color: egui::Color32, highlight: bool) {
    job.append(
        text,
        0.0,
        egui::TextFormat {
            font_id: egui::FontId::monospace(13.0),
            color: if highlight { theme::on_accent() } else { color },
            background: if highlight {
                theme::accent()
            } else {
                egui::Color32::TRANSPARENT
            },
            ..Default::default()
        },
    );
}

/// Virtualize by measured row heights so wrapping, font scaling and stack traces
/// never overlap. Parsing and filtering are cached independently of repainting.
fn log_area(
    ui: &mut egui::Ui,
    viewer: &mut Viewer,
    height: f32,
) -> egui::scroll_area::ScrollAreaOutput<()> {
    let scroll_up = ui.input(|input| input.smooth_scroll_delta.y > 0.0);
    let gutter = 42.0;
    let width = if viewer.wrap {
        (ui.available_width() - gutter - 20.0).max(80.0)
    } else {
        f32::INFINITY
    };
    let galleys: Vec<_> = viewer
        .lines
        .iter()
        .map(|line| {
            let job = line_job(line, viewer.highlight.as_ref(), width);
            ui.fonts_mut(|fonts| fonts.layout_job(job))
        })
        .collect();
    let mut offsets = vec![0.0];
    for galley in &galleys {
        offsets.push(offsets.last().unwrap() + galley.size().y.max(17.0) + 3.0);
    }
    let content_width = galleys
        .iter()
        .map(|g| g.size().x + gutter)
        .fold(ui.available_width() - 16.0, f32::max);
    let mut area = egui::ScrollArea::new([!viewer.wrap, true])
        .id_salt(("live-log", viewer.source, viewer.raw))
        .max_height(height)
        .min_scrolled_height(height)
        .auto_shrink([false, false])
        .stick_to_bottom(viewer.follow);
    if viewer.jump_to_end {
        area = area.vertical_scroll_offset((offsets.last().unwrap() - height).max(0.0));
    }
    let output = area.show_viewport(ui, |ui, viewport| {
        ui.set_min_size(egui::vec2(content_width, *offsets.last().unwrap()));
        let origin = ui.min_rect().min;
        let first = offsets
            .partition_point(|y| *y <= viewport.min.y)
            .saturating_sub(1);
        let end = offsets
            .partition_point(|y| *y < viewport.max.y)
            .min(galleys.len());
        for index in first..end {
            let line = &viewer.lines[index];
            let y = origin.y + offsets[index];
            if let Some(number) = line.number {
                ui.painter().text(
                    egui::pos2(origin.x + gutter - 10.0, y + 2.0),
                    egui::Align2::RIGHT_TOP,
                    number,
                    egui::FontId::monospace(11.0),
                    theme::hint(),
                );
            }
            let rect =
                egui::Rect::from_min_size(egui::pos2(origin.x + gutter, y), galleys[index].size());
            ui.put(
                rect,
                egui::Label::new(galleys[index].clone())
                    .selectable(true)
                    .extend(),
            )
            .context_menu(|ui| {
                if ui.button("复制此行").clicked() {
                    ui.ctx().copy_text(line.text.clone());
                    ui.close();
                }
            });
        }
        if viewer.lines.is_empty() {
            ui.label(
                egui::RichText::new(if viewer.total == 0 {
                    "暂无日志，等待游戏输出…"
                } else {
                    "没有符合条件的日志"
                })
                .color(theme::muted()),
            );
        }
    });
    if viewer.follow
        && scroll_up
        && ui.rect_contains_pointer(output.inner_rect)
        && output.state.clamped_offset().y + output.inner_rect.height() + 2.0
            < output.content_size.y
    {
        viewer.follow = false;
    }
    viewer.jump_to_end = false;
    output
}

pub fn controls(ui: &mut egui::Ui, app: &mut NsclApp) {
    if app.service.game.is_some() {
        if ui.button("停止游戏").clicked() {
            app.service.stop_game(false);
        }
        if ui.button("强制结束").clicked() {
            app.force_stop_confirm = true;
        }
    }
}

pub fn show(ctx: &egui::Context, app: &mut NsclApp) {
    if app.service.game.is_none() {
        app.force_stop_confirm = false;
    }
    if app.force_stop_confirm {
        let open = crate::accessibility::dialog(ctx, "确认强制结束游戏", 500.0, |ui| {
            ui.label("强制结束当前由 NSCL 启动的游戏可能丢失尚未保存的进度。建议先尝试停止游戏。");
            ui.horizontal(|ui| {
                if ui.button("确认强制结束").clicked() {
                    app.service.stop_game(true);
                    app.force_stop_confirm = false;
                }
                if ui.button("继续运行").clicked() {
                    app.force_stop_confirm = false;
                }
            });
        });
        if !open {
            app.force_stop_confirm = false;
        }
        if !app.force_stop_confirm {
            crate::accessibility::finish_dialog(ctx, "确认强制结束游戏");
        }
    }
    let Some(v) = app.log_view.as_mut() else {
        return;
    };
    v.poll();
    ctx.request_repaint_after(Duration::from_millis(250));
    let mut open = true;
    egui::Window::new("日志与故障诊断")
        .open(&mut open)
        .default_size(egui::vec2(1000.0, 620.0))
        .min_width(320.0)
        .max_width((ctx.content_rect().width() - 32.0).max(320.0))
        .max_height((ctx.content_rect().height() - 48.0).max(240.0))
        .show(ctx, |ui| {
            ui.spacing_mut().item_spacing = egui::vec2(8.0, 6.0);
            ui.spacing_mut().interact_size.y = 30.0;
            ui.spacing_mut().button_padding = egui::vec2(10.0, 5.0);
            ui.horizontal_wrapped(|ui| {
                if let Some(loaded) = &v.loaded
                    && !loaded.report.logs.is_empty()
                {
                    v.source = v.source.min(loaded.report.logs.len() - 1);
                    egui::ComboBox::from_id_salt("log-source")
                        .width(200.0)
                        .wrap_mode(egui::TextWrapMode::Truncate)
                        .selected_text(loaded.report.logs[v.source].name)
                        .show_ui(ui, |ui| {
                            for (index, log) in loaded.report.logs.iter().enumerate() {
                                v.dirty |= ui
                                    .selectable_value(&mut v.source, index, log.name)
                                    .changed();
                            }
                        });
                }
                if ui.button("刷新").clicked() {
                    v.refresh();
                }
                ui.checkbox(&mut v.live, "实时刷新");
                if ui.checkbox(&mut v.follow, "自动滚动").changed() && v.follow {
                    v.jump_to_end = true;
                }
                ui.checkbox(&mut v.wrap, "自动换行");
                v.dirty |= ui
                    .checkbox(&mut v.raw, "原始文本")
                    .on_hover_text("查看未经解析的原始日志")
                    .changed();
            });
            v.rebuild();
            ui.horizontal_wrapped(|ui| {
                v.dirty |= ui
                    .add(
                        egui::TextEdit::singleline(&mut v.query)
                            .hint_text("搜索内容、线程或来源")
                            .desired_width(240.0),
                    )
                    .changed();
                ui.add_enabled_ui(!v.raw, |ui| {
                    for level in Level::ALL {
                        let index = level.index();
                        let label =
                            egui::RichText::new(format!("{} {}", level.label(), v.counts[index]))
                                .color(level_color(level));
                        if ui.selectable_label(v.levels[index], label).clicked() {
                            v.levels[index] = !v.levels[index];
                            v.dirty = true;
                        }
                    }
                });
                v.rebuild();
                if ui
                    .add_enabled(!v.lines.is_empty(), egui::Button::new("复制日志"))
                    .on_hover_text("复制当前筛选结果")
                    .clicked()
                {
                    ui.ctx().copy_text(v.copy_text());
                }
                if let Some(loaded) = &v.loaded
                    && ui
                        .button("导出诊断包")
                        .on_hover_text("仅导出脱敏后的错误特征与建议")
                        .clicked()
                {
                    match crate::file_picker::save_diagnostics() {
                        Ok(Some(path)) => match loaded.report.export(&path) {
                            Ok(()) => app.log_export_status = "诊断包已导出。".into(),
                            Err(error) => app.log_export_status = error,
                        },
                        Ok(None) => {}
                        Err(error) => app.log_export_status = error,
                    }
                }
            });
            if !v.error.is_empty() {
                ui.colored_label(theme::log_error(), &v.error);
            }
            if !app.log_export_status.is_empty() {
                ui.label(&app.log_export_status);
            }
            let Some(loaded) = &v.loaded else {
                ui.spinner();
                return;
            };
            let findings = &loaded.report.findings;
            egui::CollapsingHeader::new(if findings.is_empty() {
                "故障诊断 · 未发现常见错误".to_owned()
            } else {
                format!("故障诊断 · {} 项提示", findings.len())
            })
            .id_salt("log-findings")
            .default_open(!findings.is_empty())
            .show(ui, |ui| {
                egui::ScrollArea::vertical()
                    .id_salt("findings")
                    .max_height(110.0)
                    .show(ui, |ui| {
                        if findings.is_empty() {
                            ui.label("未识别出常见错误特征，可继续查看日志。诊断仅供参考。");
                        }
                        for finding in findings {
                            ui.strong(finding.reason);
                            ui.label(finding.advice);
                            ui.label(
                                egui::RichText::new(format!(
                                    "{}：{}",
                                    finding.source, finding.line
                                ))
                                .small()
                                .color(theme::muted()),
                            );
                        }
                    });
            });
            let height = (ui.available_height() - 34.0).max(80.0);
            egui::Frame::NONE
                .fill(theme::input_bg())
                .corner_radius(6)
                .inner_margin(8)
                .show(ui, |ui| {
                    log_area(ui, v, height);
                });
            let unit = if v.raw { "行" } else { "条" };
            ui.label(
                egui::RichText::new(format!(
                    "显示 {} / {} {unit}{}",
                    v.matched,
                    v.total,
                    if v.follow {
                        " · 自动滚动"
                    } else {
                        " · 已暂停自动滚动"
                    }
                ))
                .small()
                .color(theme::muted()),
            )
            .on_hover_text(
                "每份日志读取末尾 64 KiB。XML 时间戳按系统本地时间显示；原始文本保留输入格式。",
            );
        });
    if !open {
        app.log_view = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn filtering_and_copying_keep_multiline_exception_context() {
        let mut viewer = Viewer::blank(PathBuf::new());
        viewer.loaded = Some(Loaded::new(Report {
            logs: vec![crate::diagnostics::Log { name: "启动日志", text: "[INFO] No errors found\n[ERROR] Failed\n\tat test.Client.run(Client.java:42)\nCaused by: missing\n[WARN] Optional mod".into() }],
            findings: Vec::new(),
        }));
        viewer.query = "client.java".into();
        viewer.levels = [true, false, false, false];
        viewer.rebuild();
        assert_eq!(viewer.counts, [1, 1, 1, 0]);
        assert_eq!(viewer.matched, 1);
        assert_eq!(viewer.total, 3);
        assert_eq!(viewer.lines.len(), 3);
        assert!(viewer.copy_text().contains("[ERROR] Failed"));
        assert!(viewer.copy_text().contains("Caused by:"));
        assert!(!viewer.copy_text().contains("No errors found"));
        viewer.raw = true;
        viewer.dirty = true;
        viewer.rebuild();
        assert_eq!(viewer.matched, 1);
        assert_eq!(viewer.total, 5);
    }

    #[test]
    fn log_window_controls_and_wrapped_output_fit_small_and_scaled_windows() {
        let (_root, mut app, ctx) = crate::service::tests::fixture();
        for (size, scale) in [
            (egui::vec2(1000.0, 720.0), 1.0),
            (egui::vec2(960.0, 720.0), 1.75),
        ] {
            ctx.set_zoom_factor(scale);
            let mut viewer = Viewer::blank(PathBuf::new());
            viewer.live = false;
            viewer.follow = false;
            viewer.loaded = Some(Loaded::new(Report {
                logs: vec![crate::diagnostics::Log {
                    name: "启动日志",
                    text: format!(
                        "[INFO] {}\n[WARN] optional mod",
                        "frame-ready long texture message ".repeat(8)
                    ),
                }],
                findings: Vec::new(),
            }));
            app.log_view = Some(viewer);
            for frame in 0..3 {
                let mut output = ctx.run_ui(
                    egui::RawInput {
                        screen_rect: Some(egui::Rect::from_min_size(
                            egui::Pos2::ZERO,
                            size / scale,
                        )),
                        ..Default::default()
                    },
                    |ui| show(ui.ctx(), &mut app),
                );
                output.textures_delta.clear();
                if frame < 2 {
                    output.drop_without_applying_deltas();
                    continue;
                }
                for label in ["复制日志", "导出诊断包"] {
                    let rect = crate::service::tests::text_rect(&output, label);
                    assert!(
                        ctx.content_rect().contains_rect(rect),
                        "{label} outside window at scale {scale}: {rect:?}"
                    );
                }
                assert!(!output.shapes.iter().any(|shape| matches!(&shape.shape, egui::Shape::Text(text) if text.galley.job.text.contains("诊断仅供参考"))));
                output.textures_delta.clear();
                output.drop_without_applying_deltas();
            }
        }
    }

    #[test]
    fn resuming_auto_scroll_returns_to_the_last_record() {
        let ctx = egui::Context::default();
        theme::apply(&ctx);
        let mut viewer = Viewer::blank(PathBuf::new());
        viewer.follow = false;
        viewer.loaded = Some(Loaded::new(Report {
            logs: vec![crate::diagnostics::Log {
                name: "启动日志",
                text: (0..100).map(|n| format!("[INFO] record {n}\n")).collect(),
            }],
            findings: Vec::new(),
        }));
        viewer.rebuild();
        let mut offset = 0.0;
        let mut end = 0.0;
        for frame in 0..4 {
            if frame == 2 {
                viewer.follow = true;
                viewer.jump_to_end = true;
            }
            let mut output = ctx.run_ui(egui::RawInput::default(), |ui| {
                let scroll = log_area(ui, &mut viewer, 120.0);
                offset = scroll.state.clamped_offset().y;
                end = scroll.content_size.y - scroll.inner_rect.height();
            });
            output.textures_delta.clear();
            output.drop_without_applying_deltas();
        }
        assert!(offset > 1000.0, "did not scroll: {offset}");
        assert!(
            (end - offset).abs() < 2.0,
            "last record is not visible: {offset} / {end}"
        );
    }

    #[test]
    fn wrapped_rows_have_measured_heights_and_keep_unicode_search_text() {
        let ctx = egui::Context::default();
        theme::apply(&ctx);
        let text = "[Render thread/WARN] 加载纹理失败 ".repeat(8);
        let line = Line {
            number: Some(1),
            text: text.clone(),
            prefix: 0,
            level: Level::Warn,
        };
        let query = regex::Regex::new("纹理").unwrap();
        let mut output = ctx.run_ui(egui::RawInput::default(), |ui| {
            let galley =
                ui.fonts_mut(|fonts| fonts.layout_job(line_job(&line, Some(&query), 200.0)));
            assert!(galley.size().y > 34.0);
            assert!(galley.size().x <= 200.0);
            assert_eq!(galley.job.text, text);
        });
        output.textures_delta.clear();
        output.drop_without_applying_deltas();
    }
}

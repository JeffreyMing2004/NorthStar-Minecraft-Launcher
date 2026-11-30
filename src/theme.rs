use crate::store::{Appearance, ThemeChoice};
use egui::{Color32, Context, Frame, Stroke};
thread_local! { static CURRENT: std::cell::Cell<ThemeChoice> = const { std::cell::Cell::new(ThemeChoice::Dark) }; }
thread_local! { static ACCENT: std::cell::Cell<Option<[u8; 3]>> = const { std::cell::Cell::new(None) }; }
fn choose(dark: Color32, light: Color32, contrast: Color32) -> Color32 {
    CURRENT.with(|t| match t.get() {
        ThemeChoice::Dark => dark,
        ThemeChoice::Light => light,
        ThemeChoice::HighContrast => contrast,
    })
}

/// 设置里的自定义主题色；`None` 表示使用内置主题色。
pub fn set_accent(rgb: Option<[u8; 3]>) {
    ACCENT.with(|accent| accent.set(rgb));
}

fn custom_accent([r, g, b]: [u8; 3]) -> Color32 {
    let color = Color32::from_rgb(r, g, b);
    match CURRENT.with(|t| t.get()) {
        // 浅色主题下压暗，保证白底上的对比度
        ThemeChoice::Light => color.gamma_multiply(0.62),
        _ => color,
    }
}

/// 自定义主题色的原始值，供横幅等自绘区域判断是否需要跟着换色。
fn accent_override() -> Option<Color32> {
    ACCENT.with(|accent| accent.get()).map(custom_accent)
}

pub fn window_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x15, 0x17, 0x19),
        Color32::from_rgb(0xf3, 0xf4, 0xf5),
        Color32::BLACK,
    )
}
pub fn topbar_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x19, 0x1c, 0x1e),
        Color32::from_rgb(0xff, 0xff, 0xff),
        Color32::BLACK,
    )
}
pub fn card_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x1e, 0x21, 0x24),
        Color32::from_rgb(0xff, 0xff, 0xff),
        Color32::BLACK,
    )
}
pub fn card_border() -> Color32 {
    choose(
        Color32::from_rgb(0x33, 0x38, 0x3b),
        Color32::from_rgb(0xd2, 0xd7, 0xd4),
        Color32::WHITE,
    )
}
pub fn body_text() -> Color32 {
    choose(
        Color32::from_rgb(0xe4, 0xed, 0xe8),
        Color32::from_rgb(0x1c, 0x30, 0x24),
        Color32::WHITE,
    )
}
pub fn heading() -> Color32 {
    choose(
        Color32::from_rgb(0xf0, 0xf5, 0xf1),
        Color32::from_rgb(0x10, 0x27, 0x18),
        Color32::WHITE,
    )
}
pub fn muted() -> Color32 {
    choose(
        Color32::from_rgb(0xa0, 0xb1, 0xab),
        Color32::from_rgb(0x47, 0x5e, 0x50),
        Color32::WHITE,
    )
}
pub fn hint() -> Color32 {
    choose(
        Color32::from_rgb(0x87, 0x9b, 0x93),
        Color32::from_rgb(0x52, 0x67, 0x5b),
        Color32::WHITE,
    )
}
pub fn log_error() -> Color32 {
    choose(
        Color32::from_rgb(255, 153, 153),
        Color32::from_rgb(165, 30, 45),
        Color32::from_rgb(255, 153, 153),
    )
}
pub fn log_warning() -> Color32 {
    choose(
        Color32::from_rgb(237, 199, 117),
        Color32::from_rgb(128, 83, 0),
        Color32::YELLOW,
    )
}
pub fn accent() -> Color32 {
    if let Some(color) = accent_override() {
        return color;
    }
    choose(
        Color32::from_rgb(0xb1, 0xed, 0xc7),
        Color32::from_rgb(0x17, 0x6a, 0x3e),
        Color32::from_rgb(0xff, 0xff, 0x00),
    )
}
pub fn accent_hover() -> Color32 {
    if let Some(color) = accent_override() {
        return match CURRENT.with(|t| t.get()) {
            ThemeChoice::Light => color.gamma_multiply(0.85),
            _ => color.gamma_multiply(1.18),
        };
    }
    choose(
        Color32::from_rgb(0xc7, 0xf7, 0xd8),
        Color32::from_rgb(0x12, 0x53, 0x31),
        Color32::from_rgb(0xff, 0xff, 0x00),
    )
}
pub fn on_accent() -> Color32 {
    if let Some(color) = accent_override() {
        let luma = 0.299 * color.r() as f32 + 0.587 * color.g() as f32 + 0.114 * color.b() as f32;
        return if luma > 150.0 {
            Color32::from_rgb(0x14, 0x1f, 0x1a)
        } else {
            Color32::WHITE
        };
    }
    choose(
        Color32::from_rgb(0x16, 0x34, 0x25),
        Color32::from_rgb(0xff, 0xff, 0xff),
        Color32::BLACK,
    )
}

/// 横幅里的月光与星点：自定义主题色时跟着换色，否则沿用插画配色。
/// 这里取原始色值而不是主题适配后的颜色——插画底色恒为深绿，压暗反而看不清。
pub fn banner_glow() -> Color32 {
    ACCENT
        .with(|accent| accent.get())
        .map(|[r, g, b]| Color32::from_rgb(r, g, b))
        .unwrap_or_else(star)
}
pub fn nav_text() -> Color32 {
    choose(
        Color32::from_rgb(0x9b, 0xac, 0xa5),
        Color32::from_rgb(0x3b, 0x55, 0x46),
        Color32::WHITE,
    )
}
pub fn nav_active() -> Color32 {
    accent()
}
pub fn nav_active_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x2c, 0x40, 0x36),
        Color32::from_rgb(0xdb, 0xee, 0xe1),
        Color32::from_rgb(0x2a, 0x2a, 0x00),
    )
}
pub fn hover() -> Color32 {
    choose(
        Color32::from_rgb(0x30, 0x40, 0x3b),
        Color32::from_rgb(0xd9, 0xea, 0xdd),
        Color32::from_rgb(0x30, 0x40, 0x3b),
    )
}
pub fn secondary_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x29, 0x2e, 0x30),
        Color32::from_rgb(0xeb, 0xee, 0xec),
        Color32::BLACK,
    )
}
pub fn secondary_border() -> Color32 {
    choose(
        Color32::from_rgb(0x42, 0x49, 0x46),
        Color32::from_rgb(0xa0, 0xb8, 0xa8),
        Color32::WHITE,
    )
}
pub fn input_bg() -> Color32 {
    choose(
        Color32::from_rgb(0x18, 0x1b, 0x1d),
        Color32::from_rgb(0xf6, 0xfa, 0xf7),
        Color32::BLACK,
    )
}
pub fn badge_text() -> Color32 {
    choose(
        Color32::from_rgb(0xb0, 0xd9, 0xc0),
        Color32::from_rgb(0x24, 0x5c, 0x38),
        Color32::WHITE,
    )
}
pub fn badge_border() -> Color32 {
    choose(
        Color32::from_rgb(0x3d, 0x5a, 0x4b),
        Color32::from_rgb(0x6b, 0x92, 0x78),
        Color32::WHITE,
    )
}
pub fn footer_text() -> Color32 {
    choose(
        Color32::from_rgb(0x7d, 0x92, 0x87),
        Color32::from_rgb(0x52, 0x67, 0x5b),
        Color32::WHITE,
    )
}
pub fn mountain_back() -> Color32 {
    choose(
        Color32::from_rgb(0x39, 0x60, 0x50),
        Color32::from_rgb(0x39, 0x60, 0x50),
        Color32::from_rgb(0x39, 0x60, 0x50),
    )
}
pub fn mountain_front() -> Color32 {
    choose(
        Color32::from_rgb(0x1f, 0x40, 0x36),
        Color32::from_rgb(0x1f, 0x40, 0x36),
        Color32::from_rgb(0x1f, 0x40, 0x36),
    )
}
pub fn star() -> Color32 {
    choose(
        Color32::from_rgb(0xe1, 0xef, 0xc6),
        Color32::from_rgb(0xe1, 0xef, 0xc6),
        Color32::from_rgb(0xff, 0xff, 0x00),
    )
}
pub const CONTROL_HEIGHT: f32 = 40.0;
pub const CONTROL_GAP: f32 = 10.0;
pub const TAB_GAP: f32 = 8.0;

pub fn toolbar<R>(
    ui: &mut egui::Ui,
    content: impl FnOnce(&mut egui::Ui) -> R,
) -> egui::InnerResponse<R> {
    ui.horizontal_wrapped(|ui| {
        ui.spacing_mut().item_spacing = egui::vec2(CONTROL_GAP, CONTROL_GAP);
        content(ui)
    })
}

pub fn card(padding: i8) -> Frame {
    Frame::default()
        .fill(card_bg())
        .stroke(Stroke::new(1.0, card_border()))
        .corner_radius(12.0)
        .inner_margin(egui::Margin::same(padding))
}

// 微软雅黑粗体注册为独立字体族（见 main.rs），标题文字经此使用真实粗体字重
pub fn bold_family() -> egui::FontFamily {
    egui::FontFamily::Name(std::sync::Arc::from("cjk-bold"))
}

// 四角星：参照图中的 ✦ 为细长四角星，字体回退字形不一致，改为手绘
pub fn star4(painter: &egui::Painter, center: egui::Pos2, radius: f32, color: Color32) {
    let ratio = 0.25;
    let points = [
        (0.0f32, -1.0f32),
        (ratio, -ratio),
        (1.0, 0.0),
        (ratio, ratio),
        (0.0, 1.0),
        (-ratio, ratio),
        (-1.0, 0.0),
        (-ratio, -ratio),
    ];
    let screen = |(x, y): (f32, f32)| egui::pos2(center.x + x * radius, center.y + y * radius);
    let vertices: Vec<egui::Pos2> = points.iter().map(|&p| screen(p)).collect();
    for i in 0..vertices.len() {
        let next = vertices[(i + 1) % vertices.len()];
        painter.add(egui::Shape::convex_polygon(
            vec![center, vertices[i], next],
            color,
            egui::Stroke::NONE,
        ));
    }
}

#[derive(Clone, Copy)]
pub enum Icon {
    Play,
    User,
    Download,
    Settings,
    More,
    Folder,
    Java,
    Memory,
    Network,
    Image,
    Server,
}

pub fn icon(p: &egui::Painter, rect: egui::Rect, icon: Icon, color: Color32) {
    let point = |x, y| rect.min + egui::vec2(x * rect.width(), y * rect.height());
    let stroke = Stroke::new(1.6, color);
    let line = |points: &[(f32, f32)]| {
        p.add(egui::Shape::line(
            points.iter().map(|&(x, y)| point(x, y)).collect(),
            stroke,
        ));
    };
    match icon {
        Icon::Server => {
            // 三层机架：外框加两条分层线，右边点两个指示灯。
            p.rect_stroke(
                egui::Rect::from_min_max(point(0.14, 0.2), point(0.86, 0.8)),
                2.0,
                stroke,
                egui::StrokeKind::Inside,
            );
            line(&[(0.14, 0.4), (0.86, 0.4)]);
            line(&[(0.14, 0.6), (0.86, 0.6)]);
            for y in [0.3, 0.5, 0.7] {
                p.circle_filled(point(0.72, y), rect.width() * 0.035, color);
            }
        }
        Icon::Network => {
            line(&[(0.5, 0.28), (0.5, 0.55), (0.2, 0.55), (0.2, 0.72)]);
            line(&[(0.5, 0.55), (0.8, 0.55), (0.8, 0.72)]);
            for (x, y) in [(0.5, 0.18), (0.2, 0.82), (0.8, 0.82)] {
                p.rect_stroke(
                    egui::Rect::from_center_size(point(x, y), rect.size() * 0.21),
                    1.0,
                    stroke,
                    egui::StrokeKind::Inside,
                );
            }
        }
        Icon::Play => {
            p.add(egui::Shape::convex_polygon(
                vec![point(0.28, 0.18), point(0.82, 0.5), point(0.28, 0.82)],
                Color32::TRANSPARENT,
                stroke,
            ));
        }
        Icon::User => {
            p.circle_stroke(point(0.5, 0.3), rect.width() * 0.17, stroke);
            line(&[
                (0.16, 0.87),
                (0.16, 0.78),
                (0.28, 0.6),
                (0.72, 0.6),
                (0.84, 0.78),
                (0.84, 0.87),
            ]);
        }
        Icon::Download => {
            line(&[(0.5, 0.12), (0.5, 0.65)]);
            line(&[(0.28, 0.45), (0.5, 0.67), (0.72, 0.45)]);
            line(&[(0.13, 0.7), (0.13, 0.87), (0.87, 0.87), (0.87, 0.7)]);
        }
        Icon::Settings => {
            p.circle_stroke(rect.center(), rect.width() * 0.3, stroke);
            p.circle_stroke(rect.center(), rect.width() * 0.1, stroke);
            for i in 0..8 {
                let angle = i as f32 * std::f32::consts::TAU / 8.0;
                let direction = egui::vec2(angle.cos(), angle.sin());
                p.line_segment(
                    [
                        rect.center() + direction * rect.width() * 0.3,
                        rect.center() + direction * rect.width() * 0.43,
                    ],
                    stroke,
                );
            }
        }
        Icon::More => {
            for (x, y) in [(0.29, 0.29), (0.71, 0.29), (0.29, 0.71), (0.71, 0.71)] {
                p.rect_stroke(
                    egui::Rect::from_center_size(point(x, y), rect.size() * 0.23),
                    2.0,
                    stroke,
                    egui::StrokeKind::Inside,
                );
            }
        }
        Icon::Folder => {
            line(&[
                (0.1, 0.8),
                (0.1, 0.22),
                (0.42, 0.22),
                (0.52, 0.35),
                (0.9, 0.35),
                (0.9, 0.8),
                (0.1, 0.8),
            ]);
        }
        Icon::Java => {
            line(&[(0.2, 0.4), (0.2, 0.76), (0.7, 0.76), (0.7, 0.4), (0.2, 0.4)]);
            line(&[(0.7, 0.44), (0.9, 0.44), (0.9, 0.65), (0.7, 0.65)]);
            line(&[(0.34, 0.27), (0.4, 0.16)]);
            line(&[(0.53, 0.27), (0.59, 0.16)]);
            line(&[(0.1, 0.9), (0.8, 0.9)]);
        }
        Icon::Memory => {
            p.rect_stroke(
                rect.shrink(rect.width() * 0.23),
                2.0,
                stroke,
                egui::StrokeKind::Inside,
            );
            for i in 0..3 {
                let t = 0.33 + i as f32 * 0.17;
                for (a, b) in [
                    ((0.08, t), (0.23, t)),
                    ((0.77, t), (0.92, t)),
                    ((t, 0.08), (t, 0.23)),
                    ((t, 0.77), (t, 0.92)),
                ] {
                    line(&[a, b]);
                }
            }
        }
        Icon::Image => {
            p.rect_stroke(
                rect.shrink(rect.width() * 0.12),
                3.0,
                stroke,
                egui::StrokeKind::Inside,
            );
            p.add(egui::Shape::convex_polygon(
                vec![point(0.24, 0.7), point(0.45, 0.44), point(0.66, 0.7)],
                Color32::TRANSPARENT,
                stroke,
            ));
            p.add(egui::Shape::convex_polygon(
                vec![point(0.55, 0.7), point(0.7, 0.52), point(0.85, 0.7)],
                Color32::TRANSPARENT,
                stroke,
            ));
            p.circle_stroke(point(0.36, 0.34), rect.width() * 0.06, stroke);
        }
    }
}

pub fn section_heading(ui: &mut egui::Ui, title: &str, symbol: Icon) {
    ui.horizontal(|ui| {
        let (rect, _) = ui.allocate_exact_size(egui::vec2(22.0, 28.0), egui::Sense::hover());
        icon(ui.painter(), rect.shrink(2.0), symbol, muted());
        ui.label(
            egui::RichText::new(title)
                .size(17.0)
                .family(bold_family())
                .color(heading()),
        );
    });
    ui.add_space(16.0);
}

pub fn apply(ctx: &Context) {
    CURRENT.with(|t| t.set(ThemeChoice::Dark));
    set_accent(None);
    apply_palette(ctx);
}
pub fn apply_appearance(ctx: &Context, options: &Appearance) {
    CURRENT.with(|t| t.set(options.theme));
    set_accent(options.banner.use_accent.then_some(options.banner.accent));
    let scale = if options.scale.is_finite() {
        options.scale.clamp(0.75, 1.75)
    } else {
        1.0
    };
    let accent = if options.banner.use_accent {
        let [r, g, b] = options.banner.accent;
        u32::from_be_bytes([0, r, g, b])
    } else {
        0
    };
    let value = (
        options.theme,
        scale.to_bits(),
        options.reduced_motion,
        accent,
    );
    let id = egui::Id::unique("launcher-appearance");
    if ctx.data(|d| d.get_temp::<(ThemeChoice, u32, bool, u32)>(id)) != Some(value) {
        apply_palette(ctx);
        ctx.all_styles_mut(|s| s.animation_time = if options.reduced_motion { 0.0 } else { 0.12 });
        ctx.set_zoom_factor(scale);
        ctx.data_mut(|d| d.insert_temp(id, value));
    }
}
fn apply_palette(ctx: &Context) {
    ctx.all_styles_mut(|style| {
        style.visuals = CURRENT.with(|t| {
            if t.get() == ThemeChoice::Light {
                egui::Visuals::light()
            } else {
                egui::Visuals::dark()
            }
        });
        style.visuals.panel_fill = window_bg();
        style.visuals.window_fill = card_bg();
        style.visuals.faint_bg_color = topbar_bg();
        style.visuals.hyperlink_color = accent();
        style.visuals.selection.bg_fill = nav_active_bg();
        style.visuals.selection.stroke = Stroke::new(1.0, accent());
        style.visuals.window_corner_radius = egui::CornerRadius::same(12);
        style.visuals.window_stroke = Stroke::new(1.0, card_border());
        style.visuals.widgets.noninteractive.bg_stroke = Stroke::new(1.0, card_border());
        for visuals in [
            &mut style.visuals.widgets.inactive,
            &mut style.visuals.widgets.hovered,
            &mut style.visuals.widgets.active,
        ] {
            visuals.corner_radius = egui::CornerRadius::same(6);
            visuals.bg_stroke = Stroke::new(1.0, secondary_border());
            visuals.fg_stroke = Stroke::new(1.0, body_text());
        }
        style.visuals.widgets.inactive.bg_fill = secondary_bg();
        style.visuals.widgets.inactive.weak_bg_fill = secondary_bg();
        style.visuals.widgets.hovered.bg_fill = hover();
        style.visuals.widgets.hovered.weak_bg_fill = hover();
        style.visuals.widgets.hovered.bg_stroke = Stroke::new(1.0, accent().gamma_multiply(0.65));
        style.visuals.widgets.active.bg_fill = hover();
        style.visuals.widgets.active.weak_bg_fill = hover();
        style.spacing.item_spacing = egui::vec2(CONTROL_GAP, CONTROL_GAP);
        style.spacing.button_padding = egui::vec2(14.0, 8.0);
        style.spacing.interact_size.y = CONTROL_HEIGHT;
        style.spacing.icon_width = 16.0;
        style.animation_time = 0.12;
        style
            .text_styles
            .insert(egui::TextStyle::Body, egui::FontId::proportional(14.0));
        style
            .text_styles
            .insert(egui::TextStyle::Small, egui::FontId::proportional(12.0));
        style
            .text_styles
            .insert(egui::TextStyle::Button, egui::FontId::proportional(14.0));
        style.spacing.slider_rail_height = 3.0;
        style.visuals.override_text_color = Some(body_text());
        style.visuals.extreme_bg_color = input_bg();
    });
}

pub fn spaced_text(
    painter: &egui::Painter,
    position: egui::Pos2,
    text: &str,
    size: f32,
    spacing: f32,
    color: Color32,
) {
    let job = egui::text::LayoutJob::single_section(
        text.to_owned(),
        egui::TextFormat {
            font_id: egui::FontId::proportional(size),
            color,
            extra_letter_spacing: spacing,
            ..Default::default()
        },
    );
    let galley = painter.layout_job(job);
    painter.galley(position, galley, color);
}
